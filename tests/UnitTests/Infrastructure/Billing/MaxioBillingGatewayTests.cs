using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private const string Plans = """
        [{"product":{"handle":"pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month",
          "require_credit_card":false,"archived_at":null}},
         {"product":{"handle":"old","name":"Old","price_in_cents":1,"interval":1,"interval_unit":"month",
          "archived_at":"2026-01-01T00:00:00Z"}}]
        """;

    private readonly StubHandler _handler = new();
    private readonly MaxioSettings _settings = new()
    {
        ApiKey = "test-key",
        Subdomain = "acme",
        ProductFamilyHandle = "family"
    };

    private MaxioBillingGateway Gateway() =>
        new(new HttpClient(_handler), Options.Create(_settings), NullLogger<MaxioBillingGateway>.Instance);

    [Fact]
    public async Task DerivesAddressFromSubdomainAndAuthenticates()
    {
        _handler.Enqueue(HttpStatusCode.OK, Plans);

        var plans = await Gateway().ListPlansAsync();

        var request = Assert.Single(_handler.Requests);
        Assert.Equal("https://acme.chargify.com/product_families/handle:family/products.json?page=1&per_page=200",
            request.Uri);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:x")), request.Authorization);
        Assert.Equal("pro", Assert.Single(plans).Handle);
    }

    [Theory]
    [InlineData("https://billing.example.test/maxio")]
    [InlineData("https://billing.example.test/maxio/")]
    public async Task UsesBaseUrlInPlaceOfTheSubdomain(string baseUrl)
    {
        _settings.BaseUrl = baseUrl;
        _handler.Enqueue(HttpStatusCode.OK, "[]");

        await Gateway().ListPlansAsync();

        Assert.StartsWith("https://billing.example.test/maxio/product_families/", _handler.Requests[0].Uri);
    }

    [Fact]
    public async Task SendsAnInvoicedSubscription()
    {
        _handler.Enqueue(HttpStatusCode.Created, """{"subscription":{"id":1,"state":"active"}}""");

        await Gateway().CreateSubscriptionAsync(new NewSubscription("cust-ref", "pro", "sub-ref"));

        using var body = JsonDocument.Parse(_handler.Requests[0].Body!);
        var subscription = body.RootElement.GetProperty("subscription");
        Assert.Equal("pro", subscription.GetProperty("product_handle").GetString());
        Assert.Equal("cust-ref", subscription.GetProperty("customer_reference").GetString());
        Assert.Equal("sub-ref", subscription.GetProperty("reference").GetString());
        Assert.Equal("remittance", subscription.GetProperty("payment_collection_method").GetString());
    }

    [Fact]
    public async Task ReadsSubscriptionsOfTheConfiguredFamilyOnly()
    {
        _handler.Enqueue(HttpStatusCode.OK, """
            [{"subscription":{"id":1,"state":"active","product_price_in_cents":29900,"currency":"USD",
              "next_assessment_at":"2027-01-31T22:00:00+05:00",
              "product":{"handle":"pro","name":"Pro","product_family":{"handle":"family"}}}},
             {"subscription":{"id":2,"state":"active","product":{"handle":"x","product_family":{"handle":"other"}}}}]
            """);

        var subscription = Assert.Single(await Gateway().ListSubscriptionsAsync(7));

        Assert.Equal(29900, subscription.PriceInCents);
        Assert.Equal(new DateTimeOffset(2027, 1, 31, 22, 0, 0, TimeSpan.FromHours(5)), subscription.NextBillingAt);
    }

    [Fact]
    public async Task ReturnsNullForAnUnknownCustomer()
    {
        _handler.Enqueue(HttpStatusCode.NotFound, "");

        Assert.Null(await Gateway().FindCustomerAsync("eshop:a+b@example.com"));
        Assert.EndsWith("reference=eshop%3Aa%2Bb%40example.com", _handler.Requests[0].Uri);
    }

    [Fact]
    public async Task RecognizesATakenReference()
    {
        _handler.Enqueue(HttpStatusCode.UnprocessableEntity,
            """{"errors":["Reference: must be unique - that value has been taken."]}""");

        await Assert.ThrowsAsync<DuplicateBillingReferenceException>(
            () => Gateway().CreateSubscriptionAsync(new NewSubscription("c", "pro", "s")));
    }

    [Fact]
    public async Task RetriesReadsThatAreRateLimited()
    {
        _handler.Enqueue(HttpStatusCode.TooManyRequests, "");
        _handler.Enqueue(HttpStatusCode.OK, "[]");

        await Gateway().ListPlansAsync();

        Assert.Equal(2, _handler.Requests.Count);
    }

    [Fact]
    public async Task DoesNotResendAFailedWrite()
    {
        _handler.Enqueue(HttpStatusCode.BadGateway, "");

        await Assert.ThrowsAsync<BillingUnavailableException>(
            () => Gateway().CreateSubscriptionAsync(new NewSubscription("c", "pro", "s")));
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task ReportsMissingSettingsWithoutCallingOut()
    {
        _settings.ApiKey = " ";

        var error = await Assert.ThrowsAsync<BillingConfigurationException>(() => Gateway().ListPlansAsync());

        Assert.Contains("Maxio:ApiKey", error.Message);
        Assert.Empty(_handler.Requests);
    }

    private sealed record SentRequest(string Uri, string? Authorization, string? Body);

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new();

        public List<SentRequest> Requests { get; } = new();

        public void Enqueue(HttpStatusCode status, string body) => _responses.Enqueue((status, body));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(new SentRequest(request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(),
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));

            var (status, body) = _responses.Dequeue();
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }
    }
}
