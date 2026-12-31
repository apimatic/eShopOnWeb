using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

public class MaxioBillingGatewayTests
{
    private const string SubscriptionJson = """
        {"subscription":{"id":5,"reference":"sub-ref","state":"active","product_price_in_cents":29900,"currency":"USD",
         "next_assessment_at":"2027-01-31T12:00:00Z","customer":{"id":7,"first_name":"a","last_name":"b","email":"a@b.c"},
         "product":{"id":1,"handle":"gold","name":"Gold","price_in_cents":10000,"interval":1,"interval_unit":"month",
         "product_family":{"id":2,"handle":"family"}}}}
        """;
    private static readonly NewSubscription Sale = new(7, "gold", "sub-ref");
    private static readonly NewBillingCustomer Shopper = new("cust-ref", "A", "B", "a@b.c");

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<string, HttpResponseMessage> _respond;
        public List<(string Call, string Body, Uri Uri)> Requests { get; } = new();
        public string Authorization { get; private set; }

        public StubHandler(Func<string, HttpResponseMessage> respond) => _respond = respond;

        public int Count(string call) => Requests.Count(request => request.Call == call);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var call = $"{request.Method} {request.RequestUri.AbsolutePath}";
            Requests.Add((call, request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken), request.RequestUri));
            Authorization = request.Headers.Authorization?.ToString();
            var response = _respond(call);
            response.RequestMessage = request;
            return response;
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Ok(string body) => Json(HttpStatusCode.OK, body);

    private static (MaxioBillingGateway Gateway, StubHandler Maxio) Create(Func<string, HttpResponseMessage> respond, string baseUrl = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["Maxio:ApiKey"] = "test-key",
            ["Maxio:Subdomain"] = "some-site",
            ["Maxio:ProductFamilyHandle"] = "family",
            ["Maxio:BaseUrl"] = baseUrl
        }).Build();
        var handler = new StubHandler(respond);
        var services = new ServiceCollection();
        services.AddMaxioSubscriptionBilling(configuration);
        services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => handler);
        var provider = services.BuildServiceProvider();
        return (new MaxioBillingGateway(provider.GetRequiredService<MaxioAdvancedBilling.MaxioAdvancedBillingClient>(),
            provider.GetRequiredService<IOptions<MaxioSettings>>(), TimeProvider.System, NullLogger<MaxioBillingGateway>.Instance), handler);
    }

    [Theory]
    [InlineData(null, "https://some-site.chargify.com/product_families/")]
    [InlineData("http://proxy.example:8080/maxio", "http://proxy.example:8080/maxio/product_families/")]
    public async Task ReadsPlansOfConfiguredFamilyFromConfiguredAddress(string baseUrl, string expectedStart)
    {
        var (gateway, maxio) = Create(_ => Ok("""
            [{"product":{"id":1,"handle":"gold","name":"Gold","price_in_cents":29950,"interval":1,"interval_unit":"month"}},
             {"product":{"id":2,"handle":"old","name":"Old","archived_at":"2020-01-01T00:00:00Z"}},
             {"product":{"id":3,"handle":null,"name":"No handle"}}]
            """), baseUrl);

        var plans = await gateway.ListPlansAsync(default);

        Assert.Equal(new SubscriptionPlan("gold", "Gold", null, 299.50m, 1, "month", "family"), Assert.Single(plans.Plans));
        Assert.False(plans.IsTruncated);
        var uri = Assert.Single(maxio.Requests).Uri.AbsoluteUri;
        Assert.StartsWith(expectedStart, uri);
        Assert.Contains("handle:family", Uri.UnescapeDataString(uri));
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:x")), maxio.Authorization);
    }

    [Fact]
    public async Task SaysSoWhenPlanListIsCutShort()
    {
        var page = "[" + string.Join(",", Enumerable.Repeat("""{"product":{"id":1,"handle":"p","name":"P"}}""", 200)) + "]";
        var (gateway, maxio) = Create(_ => Ok(page));

        Assert.True((await gateway.ListPlansAsync(default)).IsTruncated);
        Assert.Equal(10, maxio.Requests.Count);
    }

    [Fact]
    public async Task OnlyNotFoundMeansNoCustomer()
    {
        Assert.Null(await Create(_ => Json(HttpStatusCode.NotFound, "")).Gateway.FindCustomerAsync("r", default));

        foreach (var response in new Func<HttpResponseMessage>[]
        {
            () => Json(HttpStatusCode.Unauthorized, ""), () => Ok("<html>"), () => Ok("{}"), () => Ok("""{"customer":{"id":null}}""")
        })
        {
            var ex = await Assert.ThrowsAsync<BillingException>(() => Create(_ => response()).Gateway.FindCustomerAsync("r", default));
            Assert.Equal(BillingFailure.Unavailable, ex.Failure);
            Assert.DoesNotContain("maxio", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task SendsSubscriptionThatNeedsNoCard()
    {
        var (gateway, maxio) = Create(_ => Json(HttpStatusCode.Created, SubscriptionJson));

        var created = await gateway.CreateSubscriptionAsync(Sale, default);

        Assert.Equal(new CustomerSubscription(5, "sub-ref", "active", true, "gold", "Gold", "family", 299m, "USD", 1, "month",
            DateTimeOffset.Parse("2027-01-31T12:00:00Z"), false), created);
        var sent = JsonDocument.Parse(Assert.Single(maxio.Requests).Body).RootElement.GetProperty("subscription");
        Assert.Equal(7, sent.GetProperty("customer_id").GetInt32());
        Assert.Equal("gold", sent.GetProperty("product_handle").GetString());
        Assert.Equal("sub-ref", sent.GetProperty("reference").GetString());
        Assert.Equal("remittance", sent.GetProperty("payment_collection_method").GetString());
    }

    public static IEnumerable<object[]> UnusableAnswers() => new[]
    {
        new object[] { (Func<HttpResponseMessage>)(() => throw new HttpRequestException("connection reset")) },
        new object[] { (Func<HttpResponseMessage>)(() => throw new TaskCanceledException("attempt timed out")) },
        new object[] { (Func<HttpResponseMessage>)(() => Json(HttpStatusCode.InternalServerError, "")) },
        new object[] { (Func<HttpResponseMessage>)(() => Json(HttpStatusCode.ServiceUnavailable, "")) },
        new object[] { (Func<HttpResponseMessage>)(() => Ok("<html>")) },
        new object[] { (Func<HttpResponseMessage>)(() => Ok("{}")) }
    };

    [Theory]
    [MemberData(nameof(UnusableAnswers))]
    public async Task SubscriptionThatLandedIsFoundWithoutSendingItAgain(Func<HttpResponseMessage> answer)
    {
        var (gateway, maxio) = Create(call => call == "POST /subscriptions.json" ? answer() : Ok(SubscriptionJson));

        Assert.Equal(5, (await gateway.CreateSubscriptionAsync(Sale, default)).Id);
        Assert.Equal(1, maxio.Count("POST /subscriptions.json"));
        Assert.Equal(1, maxio.Count("GET /subscriptions/lookup.json"));
    }

    [Theory]
    [MemberData(nameof(UnusableAnswers))]
    public async Task SubscriptionThatCannotBeFoundHasUnknownOutcome(Func<HttpResponseMessage> answer)
    {
        var (gateway, maxio) = Create(call => call switch
        {
            "POST /subscriptions.json" => answer(),
            "GET /customers/7/subscriptions.json" => Ok("[]"),
            _ => Json(HttpStatusCode.NotFound, "")
        });

        var ex = await Assert.ThrowsAsync<BillingException>(() => gateway.CreateSubscriptionAsync(Sale, default));

        Assert.Equal(BillingFailure.OutcomeUnknown, ex.Failure);
        Assert.Equal(1, maxio.Count("POST /subscriptions.json"));
        Assert.Equal(1, maxio.Count("GET /customers/7/subscriptions.json"));
    }

    [Theory]
    [MemberData(nameof(UnusableAnswers))]
    public async Task CustomerThatLandedIsFoundWithoutSendingItAgain(Func<HttpResponseMessage> answer)
    {
        var (gateway, maxio) = Create(call => call == "POST /customers.json"
            ? answer()
            : Ok("""{"customer":{"id":7,"reference":"cust-ref"}}"""));

        Assert.Equal(new BillingCustomer(7, "cust-ref"), await gateway.CreateCustomerAsync(Shopper, default));
        Assert.Equal(1, maxio.Count("POST /customers.json"));
    }

    [Fact]
    public async Task CustomerThatAlreadyExistsIsReused()
    {
        var (gateway, _) = Create(call => call == "POST /customers.json"
            ? Json(HttpStatusCode.UnprocessableEntity, """{"errors":["Reference: must be unique"]}""")
            : Ok("""{"customer":{"id":7}}"""));

        Assert.Equal(7, (await gateway.CreateCustomerAsync(Shopper, default)).Id);
    }

    [Fact]
    public async Task RefusalIsReportedWithReasons()
    {
        var (gateway, _) = Create(call => call == "POST /subscriptions.json"
            ? Json(HttpStatusCode.UnprocessableEntity, """{"errors":["A payment method is required."]}""")
            : Json(HttpStatusCode.NotFound, ""));

        var ex = await Assert.ThrowsAsync<BillingException>(() => gateway.CreateSubscriptionAsync(Sale, default));

        Assert.Equal(BillingFailure.Rejected, ex.Failure);
        Assert.Contains("A payment method is required.", ex.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, BillingFailure.Busy)]
    [InlineData(HttpStatusCode.Unauthorized, BillingFailure.Unavailable)]
    public async Task DefiniteFailureIsNotReportedAsUnknown(HttpStatusCode status, BillingFailure expected)
    {
        var (gateway, maxio) = Create(_ => Json(status, ""));

        var ex = await Assert.ThrowsAsync<BillingException>(() => gateway.CreateSubscriptionAsync(Sale, default));

        Assert.Equal(expected, ex.Failure);
        Assert.Single(maxio.Requests);
    }

    [Fact]
    public async Task SubscriptionOfAnotherCustomerIsNotReturned() =>
        Assert.Null(await Create(_ => Ok(SubscriptionJson)).Gateway.FindSubscriptionAsync(8, "sub-ref", default));

    [Theory]
    [InlineData("canceled", false)]
    [InlineData("expired", false)]
    [InlineData("past_due", true)]
    [InlineData("on_hold", true)]
    [InlineData("a_state_added_later", true)]
    public async Task OnlyEndedStatesAreNotLive(string state, bool live)
    {
        var (gateway, _) = Create(_ => Ok("[" + SubscriptionJson.Replace("\"active\"", $"\"{state}\"") + "]"));

        var subscription = Assert.Single(await gateway.ListSubscriptionsAsync(7, default));

        Assert.Equal((state, live), (subscription.State, subscription.IsLive));
    }

    [Theory]
    [InlineData("key", "site", "family", null, null)]
    [InlineData("key", null, "family", "https://proxy.example/x", null)]
    [InlineData(" ", "site", "family", null, "Maxio:ApiKey")]
    [InlineData("key", "site", "", null, "Maxio:ProductFamilyHandle")]
    [InlineData("key", "", "family", " ", "Maxio:Subdomain")]
    [InlineData("key", "site.chargify.com", "family", null, "Maxio:Subdomain")]
    [InlineData("key", "site", "family", "proxy.example", "Maxio:BaseUrl")]
    public void UnusableSettingsAreRefusedByName(string apiKey, string subdomain, string family, string baseUrl, string refused)
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings
        {
            ApiKey = apiKey, Subdomain = subdomain, ProductFamilyHandle = family, BaseUrl = baseUrl
        });

        Assert.Equal(refused is null, result.Succeeded);
        if (refused is not null)
        {
            Assert.StartsWith(refused, Assert.Single(result.Failures));
        }
    }
}
