using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private const string SubscriptionJson = """
        {"subscription":{"id":5,"reference":"ref","state":"active","product_price_in_cents":29900,"currency":"USD",
        "next_assessment_at":"2030-02-01T00:00:00Z","current_period_ends_at":"2030-02-01T00:00:00Z",
        "product":{"handle":"pro","name":"Pro","price_in_cents":35000,"interval":1,"interval_unit":"month"}}}
        """;

    private readonly List<(HttpMethod Method, Uri Uri, string? Auth, string? Body)> _requests = [];
    private string _siteJson = """{"site":{"currency":"USD","relationship_invoicing_enabled":true}}""";

    private IBillingGateway Gateway(Func<HttpRequestMessage, HttpResponseMessage> respond, string? baseUrl = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "test-key",
            ["Maxio:Subdomain"] = "test-site",
            ["Maxio:ProductFamilyHandle"] = "family",
            ["Maxio:BaseUrl"] = baseUrl
        }).Build();
        var services = new ServiceCollection().AddLogging().AddMaxioBilling(configuration);
        services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new StubHandler(request =>
            {
                _requests.Add((request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(),
                    request.Content?.ReadAsStringAsync().Result));
                return request.RequestUri!.AbsolutePath.EndsWith("/site.json") ? Json(200, _siteJson) : respond(request);
            }));
        return services.BuildServiceProvider().CreateScope().ServiceProvider.GetRequiredService<IBillingGateway>();
    }

    private static HttpResponseMessage Json(int status, string json) =>
        new((HttpStatusCode)status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private int Sent(HttpMethod method) => _requests.Count(r => r.Method == method);

    private static async Task<BillingErrorKind> KindOf(Func<Task> action) =>
        (await Assert.ThrowsAsync<BillingException>(action)).Kind;

    [Fact]
    public async Task DerivesAddressFromSubdomain()
    {
        await Gateway(_ => Json(200, "[]")).ListPlansAsync(default);

        Assert.StartsWith("https://test-site.chargify.com/product_families/handle", _requests[0].Uri.AbsoluteUri);
        Assert.Contains("family/products.json", _requests[0].Uri.AbsoluteUri);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x")), _requests[0].Auth);
    }

    [Fact]
    public async Task UsesBaseUrlVerbatimWhenSet()
    {
        await Gateway(_ => Json(200, "[]"), "http://localhost:1234/proxy").ListPlansAsync(default);

        Assert.All(_requests, r => Assert.StartsWith("http://localhost:1234/proxy/", r.Uri.AbsoluteUri));
    }

    [Fact]
    public async Task ListsOnlySubscribablePlans()
    {
        var result = await Gateway(_ => Json(200, """
            [{"product":{"handle":"pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false}},
             {"product":{"handle":"old","name":"Old","price_in_cents":1,"interval":1,"interval_unit":"month","archived_at":"2020-01-01T00:00:00Z"}},
             {"product":{"handle":null,"name":"No handle","price_in_cents":1,"interval":1,"interval_unit":"month"}}]
            """)).ListPlansAsync(default);

        Assert.Equal(new SubscriptionPlan("pro", "Pro", null, 29900, "USD", 1, "month", false), Assert.Single(result.Plans));
        Assert.False(result.Truncated);
    }

    [Fact]
    public async Task ReportsTruncationWhenPagesNeverEnd()
    {
        var page = "[" + string.Join(',', Enumerable.Repeat(
            """{"product":{"handle":"p","name":"P","price_in_cents":1,"interval":1,"interval_unit":"month"}}""", 200)) + "]";

        var result = await Gateway(_ => Json(200, page)).ListPlansAsync(default);

        Assert.True(result.Truncated);
        Assert.Equal(10, _requests.Count(r => r.Uri.AbsolutePath.EndsWith("/products.json")));
    }

    [Theory]
    [InlineData(true, "remittance")]
    [InlineData(false, "invoice")]
    public async Task SendsSubscription(bool relationshipInvoicing, string collectionMethod)
    {
        _siteJson = $$$"""{"site":{"currency":"USD","relationship_invoicing_enabled":{{{(relationshipInvoicing ? "true" : "false")}}}}}""";

        var subscription = await Gateway(_ => Json(201, SubscriptionJson)).CreateSubscriptionAsync(42, "pro", "ref");

        var body = JsonDocument.Parse(_requests.Single(r => r.Method == HttpMethod.Post).Body!).RootElement.GetProperty("subscription");
        Assert.Equal(42, body.GetProperty("customer_id").GetInt32());
        Assert.Equal("pro", body.GetProperty("product_handle").GetString());
        Assert.Equal("ref", body.GetProperty("reference").GetString());
        Assert.Equal(collectionMethod, body.GetProperty("payment_collection_method").GetString());
        Assert.Equal(29900, subscription.PriceInCents);
        Assert.Equal(new DateTimeOffset(2030, 2, 1, 0, 0, 0, TimeSpan.Zero), subscription.NextBillingAt);
    }

    [Theory]
    [InlineData(500, "{}", BillingErrorKind.OutcomeUnknown)]
    [InlineData(503, "{}", BillingErrorKind.OutcomeUnknown)]
    [InlineData(201, "not json", BillingErrorKind.OutcomeUnknown)]
    [InlineData(201, "{}", BillingErrorKind.OutcomeUnknown)]
    [InlineData(401, "", BillingErrorKind.ProviderError)]
    [InlineData(429, "", BillingErrorKind.Unavailable)]
    [InlineData(422, """{"errors":["Product: is invalid"]}""", BillingErrorKind.Rejected)]
    [InlineData(422, """{"unexpected":1}""", BillingErrorKind.Rejected)]
    public async Task ClassifiesFailedCreateAndSendsItOnce(int status, string body, BillingErrorKind expected)
    {
        var gateway = Gateway(_ => Json(status, body));

        Assert.Equal(expected, await KindOf(() => gateway.CreateSubscriptionAsync(42, "pro", "ref")));
        Assert.Equal(1, Sent(HttpMethod.Post));
    }

    [Fact]
    public async Task ReportsUnknownOutcomeWhenConnectionFailsDuringCreate()
    {
        var gateway = Gateway(_ => throw new HttpRequestException("connection reset"));

        Assert.Equal(BillingErrorKind.OutcomeUnknown, await KindOf(() => gateway.CreateSubscriptionAsync(42, "pro", "ref")));
        Assert.Equal(BillingErrorKind.OutcomeUnknown,
            await KindOf(() => gateway.CreateCustomerAsync(new NewBillingCustomer("ref", "A", "B", "a@example.com"))));
        Assert.Equal(2, Sent(HttpMethod.Post));
    }

    [Theory]
    [InlineData("""{"errors":["Reference: has already been taken"]}""")]
    [InlineData("""{"errors":{"customer":"has already been taken"}}""")]
    [InlineData("""{"errors":{"reference":"has already been taken"}}""")]
    public async Task ReadsEveryShapeOfCustomerRejection(string body)
    {
        var gateway = Gateway(_ => Json(422, body));

        var exception = await Assert.ThrowsAsync<BillingException>(
            () => gateway.CreateCustomerAsync(new NewBillingCustomer("ref", "A", "B", "a@example.com")));

        Assert.Equal(BillingErrorKind.Rejected, exception.Kind);
        Assert.Contains("has already been taken", exception.Message);
    }

    [Fact]
    public async Task TreatsOnlyNotFoundAsAbsent()
    {
        var gateway = Gateway(_ => Json(404, ""));

        Assert.Null(await gateway.FindCustomerAsync("ref", default));
        Assert.Null(await gateway.FindSubscriptionAsync("ref", default));
    }

    [Theory]
    [InlineData(401, "", BillingErrorKind.ProviderError, 1)]
    [InlineData(200, "not json", BillingErrorKind.ProviderError, 1)]
    [InlineData(200, """{"customer":{}}""", BillingErrorKind.ProviderError, 1)]
    [InlineData(500, "", BillingErrorKind.Unavailable, 3)]
    public async Task DoesNotMistakeFailedLookupForAbsence(int status, string body, BillingErrorKind expected, int attempts)
    {
        var gateway = Gateway(_ => Json(status, body));

        Assert.Equal(expected, await KindOf(() => gateway.FindCustomerAsync("ref", default)));
        Assert.Equal(attempts, Sent(HttpMethod.Get));
    }

    [Theory]
    [InlineData("canceled", false, true)]
    [InlineData("active", true, false)]
    public async Task HasNoNextBillingDateWhenNotRenewing(string state, bool cancelAtEnd, bool ended)
    {
        var json = SubscriptionJson.Replace("\"active\"", $"\"{state}\",\"cancel_at_end_of_period\":{(cancelAtEnd ? "true" : "false")}");

        var subscription = Assert.Single(await Gateway(_ => Json(200, $"[{json}]")).ListSubscriptionsAsync(42, default));

        Assert.Null(subscription.NextBillingAt);
        Assert.Equal(ended, subscription.HasEnded);
    }

    [Fact]
    public async Task TreatsUnrecognisedStateAsNotEnded()
    {
        var json = SubscriptionJson.Replace("\"active\"", "\"brand_new_state\"");

        var subscription = await Gateway(_ => Json(200, json)).FindSubscriptionAsync("ref", default);

        Assert.Equal("brand_new_state", subscription!.State);
        Assert.False(subscription.HasEnded);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = respond(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
