using System.Net;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private readonly StubHandler _handler = new();

    private MaxioBillingGateway Gateway(string? baseUrl = null, string? subdomain = "acme", string? apiKey = "test-key") =>
        new(new HttpClient(_handler),
            Options.Create(new MaxioSettings { ApiKey = apiKey, Subdomain = subdomain, ProductFamilyHandle = "my-family", BaseUrl = baseUrl }),
            NullLogger<MaxioBillingGateway>.Instance);

    [Fact]
    public async Task DerivesTheAddressFromTheSubdomainAndAuthenticates()
    {
        _handler.Respond(HttpStatusCode.OK, "[]");

        await Gateway().ListPlansAsync();

        var request = Assert.Single(_handler.Requests);
        Assert.Equal("https://acme.chargify.com/product_families/handle:my-family/products.json?page=1&per_page=200", request.Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x")), request.Authorization);
    }

    [Theory]
    [InlineData("http://localhost:9999/maxio")]
    [InlineData("http://localhost:9999/maxio/")]
    public async Task UsesTheBaseUrlOverrideIncludingItsPath(string baseUrl)
    {
        _handler.Respond(HttpStatusCode.NotFound);

        await Gateway(baseUrl, subdomain: null).FindCustomerByReferenceAsync("eshop:a+b@example.com");

        Assert.Equal("http://localhost:9999/maxio/customers/lookup.json?reference=eshop%3Aa%2Bb%40example.com",
            Assert.Single(_handler.Requests).Url);
    }

    [Fact]
    public async Task ListsOnlyActivePlansWithHandles()
    {
        _handler.Respond(HttpStatusCode.OK, """
            [{"product":{"handle":"pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month",
                         "require_credit_card":false,"archived_at":null,"product_family":{"handle":"my-family"}}},
             {"product":{"handle":"old","name":"Old","price_in_cents":1,"archived_at":"2020-01-01T00:00:00Z"}},
             {"product":{"handle":null,"name":"Nameless","price_in_cents":1}}]
            """);

        var plan = Assert.Single(await Gateway().ListPlansAsync());

        Assert.Equal(new SubscriptionPlan("pro", "Pro", null, 29900, 1, "month", "my-family", false), plan);
    }

    [Fact]
    public async Task CreatesAnInvoicedSubscription()
    {
        _handler.Respond(HttpStatusCode.Created, """
            {"subscription":{"id":5,"state":"active","product_price_in_cents":2900,"currency":"USD","reference":"r",
              "next_assessment_at":"2027-01-23T10:00:00+05:00",
              "product":{"handle":"basic","name":"Basic","price_in_cents":3900,"interval":1,"interval_unit":"month",
                         "product_family":{"handle":"my-family"}}}}
            """);

        var subscription = await Gateway().CreateSubscriptionAsync(new NewSubscription(7, "basic", "r"));

        Assert.Equal(2900, subscription.PriceInCents);
        Assert.Equal(DateTimeOffset.Parse("2027-01-23T10:00:00+05:00"), subscription.NextBillingAt);
        Assert.Equal("""{"subscription":{"product_handle":"basic","customer_id":7,"payment_collection_method":"remittance","reference":"r"}}""",
            Assert.Single(_handler.Requests).Body);
    }

    [Fact]
    public async Task ReportsATakenReference()
    {
        _handler.Respond(HttpStatusCode.UnprocessableEntity, """{"errors":["Reference: must be unique - that value has been taken."]}""");

        await Assert.ThrowsAsync<DuplicateBillingReferenceException>(
            () => Gateway().CreateSubscriptionAsync(new NewSubscription(7, "basic", "r")));
    }

    [Theory]
    [InlineData("""{"errors":["No payment method was on file for the $299.00 balance"]}""", "No payment method")]
    [InlineData("""{"errors":{"email":"is invalid"}}""", "email: is invalid")]
    public async Task ReportsRejections(string body, string expected)
    {
        _handler.Respond(HttpStatusCode.UnprocessableEntity, body);

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(
            () => Gateway().CreateSubscriptionAsync(new NewSubscription(7, "basic", "r")));

        Assert.Contains(expected, exception.Message);
    }

    [Fact]
    public async Task RetriesReads()
    {
        _handler.Respond(HttpStatusCode.ServiceUnavailable);
        _handler.Respond(HttpStatusCode.OK, "[]");

        Assert.Empty(await Gateway().ListSubscriptionsAsync(7));
        Assert.Equal(2, _handler.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task DoesNotRetryWrites(HttpStatusCode status)
    {
        _handler.Respond(status);

        await Assert.ThrowsAnyAsync<BillingUnavailableException>(
            () => Gateway().CreateSubscriptionAsync(new NewSubscription(7, "basic", "r")));
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task ReportsAMissingProductFamilyAsConfigurationError()
    {
        _handler.Respond(HttpStatusCode.NotFound);

        await Assert.ThrowsAsync<BillingNotConfiguredException>(() => Gateway().ListPlansAsync());
    }

    [Theory]
    [InlineData(null, "acme", null)]
    [InlineData("key", null, null)]
    [InlineData("key", "evil.example.com/", null)]
    [InlineData("key", "acme", "not a url")]
    public async Task SendsNothingWhenMisconfigured(string? apiKey, string? subdomain, string? baseUrl)
    {
        await Assert.ThrowsAsync<BillingNotConfiguredException>(() => Gateway(baseUrl, subdomain, apiKey).ListPlansAsync());
        Assert.Empty(_handler.Requests);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new();

        public List<(string Url, string? Authorization, string? Body)> Requests { get; } = new();

        public void Respond(HttpStatusCode status, string body = "") => _responses.Enqueue((status, body));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var sent = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(), sent));

            var (status, body) = _responses.Dequeue();
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
