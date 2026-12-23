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
    private readonly MaxioOptions _options = new() { ApiKey = "test-key", Subdomain = "acme", ProductFamilyHandle = "family" };

    private MaxioBillingGateway CreateGateway(HttpMessageHandler? handler = null) =>
        new(new HttpClient(handler ?? _handler), Options.Create(_options), NullLogger<MaxioBillingGateway>.Instance);

    [Theory]
    [InlineData(null, "https://acme.chargify.com/")]
    [InlineData("", "https://acme.chargify.com/")]
    [InlineData("http://localhost:9999", "http://localhost:9999/")]
    [InlineData("https://proxy.example.com/maxio", "https://proxy.example.com/maxio/")]
    public async Task UsesTheBaseUrlOverrideOrDerivesItFromTheSubdomain(string? baseUrl, string expected)
    {
        _options.BaseUrl = baseUrl;
        _handler.Respond(HttpStatusCode.OK, "[]");

        await CreateGateway().ListPlansAsync();

        Assert.Equal(expected + "product_families/handle:family/products.json?page=1&per_page=200",
            _handler.Requests[0].Uri);
    }

    [Fact]
    public async Task AuthenticatesWithTheApiKeyAsUserName()
    {
        _handler.Respond(HttpStatusCode.OK, "[]");

        await CreateGateway().ListPlansAsync();

        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x")), _handler.Requests[0].Authorization);
    }

    [Fact]
    public async Task MapsProductsAndSkipsArchivedOnes()
    {
        _handler.Respond(HttpStatusCode.OK, """
            [{"product":{"handle":"pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false,"archived_at":null}},
             {"product":{"handle":"old","name":"Old","price_in_cents":1,"interval":1,"interval_unit":"month","archived_at":"2020-01-01T00:00:00-05:00"}}]
            """);

        var plan = Assert.Single(await CreateGateway().ListPlansAsync());

        Assert.Equal(("pro", 29900L, "month"), (plan.Handle, plan.PriceInCents, plan.IntervalUnit));
    }

    [Fact]
    public async Task ReturnsNullForAnUnknownCustomerAndEscapesTheReference()
    {
        _handler.Respond(HttpStatusCode.NotFound, "");

        var customer = await CreateGateway().FindCustomerAsync("eshoponweb:a+b@example.com");

        Assert.Null(customer);
        Assert.EndsWith("customers/lookup.json?reference=eshoponweb%3Aa%2Bb%40example.com", _handler.Requests[0].Uri);
    }

    [Theory]
    [InlineData(true, "remittance")]
    [InlineData(false, "invoice")]
    public async Task CreatesAnInvoiceBilledSubscription(bool relationshipInvoicing, string collectionMethod)
    {
        var enabled = relationshipInvoicing ? "true" : "false";
        _handler.Respond(HttpStatusCode.OK, "{\"site\":{\"relationship_invoicing_enabled\":" + enabled + "}}");
        _handler.Respond(HttpStatusCode.Created, """
            {"subscription":{"id":7,"state":"active","reference":"r","product_price_in_cents":29900,"currency":"USD",
             "next_assessment_at":"2027-01-23T18:52:40+05:00","product":{"handle":"pro","name":"Pro","interval":1,"interval_unit":"month"}}}
            """);

        var subscription = await CreateGateway().CreateSubscriptionAsync(new NewSubscription(5, "pro", "r"));

        var sent = _handler.Requests[1];
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal("https://acme.chargify.com/subscriptions.json", sent.Uri);
        Assert.Equal("{\"subscription\":{\"product_handle\":\"pro\",\"customer_id\":5,\"reference\":\"r\",\"payment_collection_method\":\"" + collectionMethod + "\"}}", sent.Body);
        Assert.Equal(DateTimeOffset.Parse("2027-01-23T18:52:40+05:00"), subscription.NextBillingAt);
    }

    [Fact]
    public async Task ReportsNoNextBillingDateForACanceledSubscription()
    {
        _handler.Respond(HttpStatusCode.OK,
            """[{"subscription":{"id":7,"state":"canceled","next_assessment_at":"2027-01-23T18:52:40+05:00"}}]""");

        var subscription = Assert.Single(await CreateGateway().ListSubscriptionsAsync(5));

        Assert.Null(subscription.NextBillingAt);
    }

    [Theory]
    [InlineData("""{"errors":["Reference: must be unique - that value has been taken."]}""", "Reference: must be unique - that value has been taken.")]
    [InlineData("""{"errors":{"customer":"can't be blank"}}""", "customer: can't be blank")]
    public async Task ReadsValidationErrors(string body, string expected)
    {
        _handler.Respond(HttpStatusCode.UnprocessableEntity, body);

        var exception = await Assert.ThrowsAsync<BillingException>(
            () => CreateGateway().CreateCustomerAsync(new NewBillingCustomer("r", "a", "b", "c@d.e")));

        Assert.Equal(BillingFailure.Rejected, exception.Failure);
        Assert.Equal(expected, Assert.Single(exception.Errors));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, BillingFailure.Misconfigured)]
    [InlineData(HttpStatusCode.TooManyRequests, BillingFailure.RateLimited)]
    [InlineData(HttpStatusCode.InternalServerError, BillingFailure.Unavailable)]
    public async Task ClassifiesFailures(HttpStatusCode status, BillingFailure expected)
    {
        _handler.Respond(status, "");

        var exception = await Assert.ThrowsAsync<BillingException>(() => CreateGateway().ListPlansAsync());

        Assert.Equal(expected, exception.Failure);
    }

    [Fact]
    public async Task FailsClearlyWithoutCallingOutWhenNotConfigured()
    {
        _options.ApiKey = "";

        var exception = await Assert.ThrowsAsync<BillingException>(() => CreateGateway().ListPlansAsync());

        Assert.Equal(BillingFailure.Misconfigured, exception.Failure);
        Assert.Contains("Maxio:ApiKey", exception.Message);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task RetriesReadsButNeverWrites()
    {
        var retrying = new MaxioRetryHandler(TimeSpan.Zero) { InnerHandler = _handler };
        _handler.Respond(HttpStatusCode.ServiceUnavailable, "");
        _handler.Respond(HttpStatusCode.OK, "[]");

        await CreateGateway(retrying).ListPlansAsync();
        Assert.Equal(2, _handler.Requests.Count);

        _handler.Requests.Clear();
        _handler.Respond(HttpStatusCode.ServiceUnavailable, "");
        await Assert.ThrowsAsync<BillingException>(
            () => CreateGateway(retrying).CreateCustomerAsync(new NewBillingCustomer("r", "a", "b", "c@d.e")));
        Assert.Single(_handler.Requests);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new();

        public List<(HttpMethod Method, string Uri, string? Authorization, string? Body)> Requests { get; } = new();

        public void Respond(HttpStatusCode status, string body) => _responses.Enqueue((status, body));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(), body));

            var (status, content) = _responses.Dequeue();
            return new HttpResponseMessage(status) { Content = new StringContent(content, Encoding.UTF8, "application/json") };
        }
    }
}
