using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

/// <summary>
/// Exercises the gateway as registered by the app, resilience handler included. Payloads are trimmed-down real Maxio responses.
/// </summary>
public class MaxioBillingGatewayTests
{
    private const string SUBSCRIPTION = """
        {"subscription":{"id":7,"state":"STATE","reference":"r-1","currency":"USD","product_price_in_cents":29950,"cancel_at_end_of_period":CANCEL,
        "next_assessment_at":"2027-01-31T12:08:55+05:00","product":{"handle":"pro","name":"Pro Plan","price_in_cents":1,"interval":1,"interval_unit":"month"}}}
        """;

    private readonly List<(string Method, string Url, string? Authorization, string? Body)> _requests = new();
    private Func<int, (HttpStatusCode, string)> _respond = _ => (HttpStatusCode.OK, "[]");

    [Theory]
    [InlineData(null, "https://acme.chargify.com/")]
    [InlineData("", "https://acme.chargify.com/")]
    [InlineData("https://acme.ebilling.maxio.com", "https://acme.ebilling.maxio.com/")]
    [InlineData("http://localhost:1234/proxy/maxio", "http://localhost:1234/proxy/maxio/")]
    [InlineData("http://localhost:1234/proxy/maxio/", "http://localhost:1234/proxy/maxio/")]
    public async Task UsesConfiguredAddressFamilyAndKey(string? baseUrl, string expectedBase)
    {
        await CreateGateway(baseUrl: baseUrl).ListPlansAsync();

        var request = Assert.Single(_requests);
        Assert.Equal(expectedBase + "product_families/handle:my-family/products.json?page=1&per_page=200", request.Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("key:x")), request.Authorization);
    }

    [Fact]
    public async Task ListsSubscribablePlansByPrice()
    {
        _respond = _ => (HttpStatusCode.OK, """
            [{"product":{"handle":"pro","name":"Pro Plan","description":null,"price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false,"archived_at":null}},
             {"product":{"handle":"old","name":"Old","price_in_cents":100,"interval":1,"interval_unit":"month","require_credit_card":false,"archived_at":"2026-07-22T10:54:24+05:00"}},
             {"product":{"handle":null,"name":"No handle","price_in_cents":100,"interval":1,"interval_unit":"month"}},
             {"product":{"handle":"card","name":"Card","description":"d","price_in_cents":550,"interval":30,"interval_unit":"day","require_credit_card":true,"archived_at":null}}]
            """);

        var plans = await CreateGateway().ListPlansAsync();

        Assert.Equal(new[]
        {
            new SubscriptionPlan("card", "Card", "d", 5.50m, 30, "day", true),
            new SubscriptionPlan("pro", "Pro Plan", null, 299m, 1, "month", false)
        }, plans);
    }

    [Fact]
    public async Task ReadsEveryPageOfSubscriptions()
    {
        var one = SUBSCRIPTION.Replace("STATE", "active").Replace("CANCEL", "false");
        _respond = n => (HttpStatusCode.OK, $"[{string.Join(',', Enumerable.Repeat(one, n == 1 ? 200 : 3))}]");

        var subscriptions = await CreateGateway().ListSubscriptionsAsync(5);

        Assert.Equal(203, subscriptions.Count);
        Assert.EndsWith("customers/5/subscriptions.json?page=2&per_page=200", _requests[1].Url);
    }

    [Theory]
    [InlineData("active", "false", false, true)]
    [InlineData("past_due", "false", false, true)]
    [InlineData("active", "true", false, false)]
    [InlineData("on_hold", "false", false, false)]
    [InlineData("canceled", "false", true, false)]
    [InlineData("expired", "false", true, false)]
    public async Task MapsSubscription(string state, string cancelAtEnd, bool hasEnded, bool hasNextBillingDate)
    {
        _respond = _ => (HttpStatusCode.OK, SUBSCRIPTION.Replace("STATE", state).Replace("CANCEL", cancelAtEnd));

        var subscription = await CreateGateway().FindSubscriptionAsync("a+b");

        Assert.EndsWith("subscriptions/lookup.json?reference=a%2Bb", Assert.Single(_requests).Url);
        Assert.Equal(state, subscription!.State);
        Assert.Equal(299.50m, subscription.Price);
        Assert.Equal("Pro Plan", subscription.PlanName);
        Assert.Equal(hasEnded, subscription.HasEnded);
        Assert.Equal(hasNextBillingDate ? DateTimeOffset.Parse("2027-01-31T07:08:55Z") : null, subscription.NextBillingDate);
    }

    [Fact]
    public async Task ReturnsNullWhenNotFound()
    {
        _respond = _ => (HttpStatusCode.NotFound, "");

        Assert.Null(await CreateGateway().FindCustomerAsync("x"));
        Assert.Null(await CreateGateway().FindSubscriptionAsync("x"));
    }

    [Fact]
    public async Task SendsDocumentedRequestBodies()
    {
        _respond = n => n == 1
            ? (HttpStatusCode.Created, """{"customer":{"id":5,"reference":"c"}}""")
            : (HttpStatusCode.Created, SUBSCRIPTION.Replace("STATE", "active").Replace("CANCEL", "false"));
        var gateway = CreateGateway();

        var customer = await gateway.CreateCustomerAsync(new NewBillingCustomer("c", "First", "Last", "e@example.com"));
        await gateway.CreateSubscriptionAsync(customer.Id, "pro", "c-pro-1");

        Assert.Equal(new BillingCustomer(5, "c"), customer);
        AssertJson("""{"customer":{"first_name":"First","last_name":"Last","email":"e@example.com","reference":"c"}}""", _requests[0].Body);
        AssertJson("""{"subscription":{"customer_id":5,"product_handle":"pro","reference":"c-pro-1","payment_collection_method":"remittance"}}""", _requests[1].Body);
    }

    [Theory]
    [InlineData("""{"errors":["One.","Two."]}""", "One. Two.")]
    [InlineData("""{"errors":{"customer":"can't be blank"}}""", "customer: can't be blank")]
    [InlineData("<html/>", "The billing system rejected the request.")]
    public async Task ReportsRejection(string body, string expectedMessage)
    {
        _respond = _ => (HttpStatusCode.UnprocessableEntity, body);

        var exception = await Assert.ThrowsAsync<BillingRequestRejectedException>(() => CreateGateway().CreateSubscriptionAsync(1, "p", "r"));

        Assert.Equal(expectedMessage, exception.Message);
        Assert.Single(_requests);
    }

    [Fact]
    public async Task RetriesTransientFailureOfCreate()
    {
        _respond = n => n == 1
            ? (HttpStatusCode.ServiceUnavailable, "")
            : (HttpStatusCode.Created, SUBSCRIPTION.Replace("STATE", "active").Replace("CANCEL", "false"));

        var subscription = await CreateGateway().CreateSubscriptionAsync(1, "pro", "r-1");

        Assert.Equal(7, subscription.Id);
        Assert.Equal(2, _requests.Count);
        Assert.Equal(_requests[0].Body, _requests[1].Body);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "HTTP Basic: Access denied.")]
    [InlineData(HttpStatusCode.NotFound, "")]
    [InlineData(HttpStatusCode.OK, "<html>Sign in</html>")]
    public async Task ReportsUnavailableWithoutDetails(HttpStatusCode statusCode, string body)
    {
        _respond = _ => (statusCode, body);

        var exception = await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateGateway().ListPlansAsync());

        Assert.Equal("Subscription billing is temporarily unavailable. Please try again later.", exception.Message);
    }

    [Theory]
    [InlineData(null, "acme", null)]
    [InlineData("key", null, null)]
    [InlineData("key", "acme.example.com/", null)]
    [InlineData("key", "acme", "not a url")]
    public async Task SendsNothingWhenMisconfigured(string? apiKey, string? subdomain, string? baseUrl)
    {
        await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateGateway(apiKey, subdomain, baseUrl).ListPlansAsync());
        Assert.Empty(_requests);
    }

    private ISubscriptionBillingGateway CreateGateway(string? apiKey = "key", string? subdomain = "acme", string? baseUrl = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = apiKey,
            ["Maxio:Subdomain"] = subdomain,
            ["Maxio:ProductFamilyHandle"] = "my-family",
            ["Maxio:BaseUrl"] = baseUrl
        }).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaxioBilling(configuration);
        services.ConfigureAll<HttpClientFactoryOptions>(options =>
            options.HttpMessageHandlerBuilderActions.Add(builder => builder.PrimaryHandler = new StubHandler(this)));
        return services.BuildServiceProvider().CreateScope().ServiceProvider.GetRequiredService<ISubscriptionBillingGateway>();
    }

    private static void AssertJson(string expected, string? actual)
    {
        using var expectedJson = JsonDocument.Parse(expected);
        using var actualJson = JsonDocument.Parse(actual!);
        Assert.Equal(JsonSerializer.Serialize(expectedJson), JsonSerializer.Serialize(actualJson));
    }

    private class StubHandler : HttpMessageHandler
    {
        private readonly MaxioBillingGatewayTests _test;

        public StubHandler(MaxioBillingGatewayTests test) => _test = test;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            _test._requests.Add((request.Method.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(), body));
            var (statusCode, content) = _test._respond(_test._requests.Count);
            return new HttpResponseMessage(statusCode)
            {
                RequestMessage = request,
                Content = new StringContent(content, Encoding.UTF8, "application/json")
            };
        }
    }
}
