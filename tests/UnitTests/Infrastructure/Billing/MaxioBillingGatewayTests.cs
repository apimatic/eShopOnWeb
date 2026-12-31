using System.Net;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private const string Subscription = """
        {"subscription":{"id":7,"state":"active","reference":"r","product_price_in_cents":29900,"currency":"USD",
         "next_assessment_at":"2027-01-31T21:27:16+05:00","created_at":"2026-12-31T21:27:16+05:00",
         "product":{"handle":"pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}}}
        """;

    private readonly StubHandler _handler = new();
    private readonly MaxioOptions _options = new()
    {
        ApiKey = "test-key",
        Subdomain = "acme",
        ProductFamilyHandle = "family"
    };

    private MaxioBillingGateway Gateway() =>
        new(new HttpClient(_handler), Options.Create(_options), NullLogger<MaxioBillingGateway>.Instance);

    [Fact]
    public async Task DerivesTheBaseAddressFromTheSubdomainAndAuthenticates()
    {
        _handler.Respond(HttpStatusCode.OK, "[]");

        await Gateway().ListPlansAsync(CancellationToken.None);

        var request = Assert.Single(_handler.Requests);
        Assert.Equal("https://acme.chargify.com/product_families/handle:family/products.json?page=1&per_page=200",
            request.Uri);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x")), request.Authorization);
    }

    [Fact]
    public async Task UsesTheBaseUrlOverrideIncludingItsPath()
    {
        _options.BaseUrl = "http://localhost:9999/maxio";
        _handler.Respond(HttpStatusCode.NotFound, "");

        var customer = await Gateway().FindCustomerByReferenceAsync("a@b.com", CancellationToken.None);

        Assert.Null(customer);
        Assert.Equal("http://localhost:9999/maxio/customers/lookup.json?reference=a%40b.com",
            Assert.Single(_handler.Requests).Uri);
    }

    [Fact]
    public async Task SendsAnInvoiceBilledSubscriptionAndReadsTheAnswer()
    {
        _handler.Respond(HttpStatusCode.Created, Subscription);

        var subscription = await Gateway().CreateSubscriptionAsync(5, "pro", "r", CancellationToken.None);

        Assert.Equal(
            """{"subscription":{"customer_id":5,"product_handle":"pro","reference":"r","payment_collection_method":"remittance"}}""",
            Assert.Single(_handler.Requests).Body);
        Assert.Equal((7, "pro", 29900, "active"),
            (subscription.Id, subscription.PlanHandle, subscription.PriceInCents, subscription.State));
        Assert.Equal(DateTimeOffset.Parse("2027-01-31T21:27:16+05:00"), subscription.NextBillingAt);
    }

    [Theory]
    [InlineData("""{"errors":["No payment method"]}""", "No payment method")]
    [InlineData("""{"errors":{"customer":"is invalid"}}""", "customer: is invalid")]
    public async Task ReportsARefusedWriteWithItsReasons(string body, string expected)
    {
        _handler.Respond(HttpStatusCode.UnprocessableEntity, body);

        var exception = await Assert.ThrowsAsync<BillingRequestRejectedException>(
            () => Gateway().CreateSubscriptionAsync(5, "pro", "r", CancellationToken.None));

        Assert.Equal(expected, Assert.Single(exception.Errors));
    }

    [Fact]
    public async Task ReportsRefusedCredentialsAsAConfigurationProblem()
    {
        _handler.Respond(HttpStatusCode.Unauthorized, "HTTP Basic: Access denied.");

        await Assert.ThrowsAsync<BillingConfigurationException>(
            () => Gateway().ListPlansAsync(CancellationToken.None));
    }

    [Fact]
    public async Task RetriesAReadThatFailsBriefly()
    {
        _handler.Respond(HttpStatusCode.ServiceUnavailable, "");
        _handler.Respond(HttpStatusCode.OK, "[]");

        await Gateway().ListSubscriptionsAsync(5, CancellationToken.None);

        Assert.Equal(2, _handler.Requests.Count);
    }

    [Fact]
    public async Task NeverResendsAWrite()
    {
        _handler.Respond(HttpStatusCode.ServiceUnavailable, "");

        await Assert.ThrowsAsync<BillingUnavailableException>(
            () => Gateway().CreateSubscriptionAsync(5, "pro", "r", CancellationToken.None));

        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task ReportsMissingSettingsWithoutCallingOut()
    {
        _options.ApiKey = null;

        var exception = await Assert.ThrowsAsync<BillingConfigurationException>(
            () => Gateway().ListPlansAsync(CancellationToken.None));

        Assert.Contains("Maxio:ApiKey", exception.Message);
        Assert.Empty(_handler.Requests);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new();

        public List<(string Uri, string? Authorization, string? Body)> Requests { get; } = new();

        public void Respond(HttpStatusCode status, string body) => _responses.Enqueue((status, body));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(),
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));
            var (status, body) = _responses.Dequeue();
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }
    }
}
