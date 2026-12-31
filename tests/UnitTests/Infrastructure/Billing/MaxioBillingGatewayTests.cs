using System.Net;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new();

        public List<(string Method, string Url, string? Authorization, string Body)> Requests { get; } = new();

        public StubHandler Returns(HttpStatusCode status, string body = "")
        {
            _responses.Enqueue((status, body));
            return this;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(),
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            var (status, body) = _responses.Dequeue();
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private readonly StubHandler _handler = new();

    private MaxioBillingGateway CreateGateway(MaxioOptions? options = null)
    {
        options ??= new MaxioOptions { ApiKey = "test-key", Subdomain = "acme", ProductFamilyHandle = "family" };
        var http = new HttpClient(_handler);
        if (options.TryGetBaseAddress(out var baseAddress))
        {
            http.BaseAddress = baseAddress;
        }

        return new MaxioBillingGateway(http, Options.Create(options), new MemoryCache(new MemoryCacheOptions()),
            NullLogger<MaxioBillingGateway>.Instance) { RetryDelay = TimeSpan.Zero };
    }

    [Theory]
    [InlineData("acme", null, "https://acme.chargify.com/")]
    [InlineData("acme", "", "https://acme.chargify.com/")]
    [InlineData("acme", "https://acme.ebilling.maxio.com", "https://acme.ebilling.maxio.com/")]
    [InlineData(null, "http://localhost:9/maxio/api", "http://localhost:9/maxio/api/")]
    public void BaseUrlOverridesTheSubdomain(string? subdomain, string? baseUrl, string expected)
    {
        var options = new MaxioOptions { Subdomain = subdomain, BaseUrl = baseUrl };

        Assert.True(options.TryGetBaseAddress(out var address));
        Assert.Equal(expected, address!.AbsoluteUri);
    }

    [Fact]
    public async Task ListsPlansOfTheConfiguredFamilyWithTheSiteCurrency()
    {
        _handler.Returns(HttpStatusCode.OK, """{"site":{"currency":"EUR"}}""")
            .Returns(HttpStatusCode.OK, """
                [{"product":{"handle":"pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false,"archived_at":null}},
                 {"product":{"handle":"old","name":"Old","price_in_cents":1,"archived_at":"2020-01-01T00:00:00Z"}}]
                """);

        var plan = Assert.Single(await CreateGateway().ListPlansAsync());

        Assert.Equal(("pro", 299m, "EUR", "month", false),
            (plan.Handle, plan.Price, plan.Currency, plan.IntervalUnit, plan.RequiresPaymentMethod));
        Assert.Equal("https://acme.chargify.com/product_families/handle:family/products.json?page=1&per_page=200",
            _handler.Requests[1].Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:X")),
            _handler.Requests[1].Authorization);
    }

    [Fact]
    public async Task CreatesAnInvoiceBilledSubscription()
    {
        _handler.Returns(HttpStatusCode.Created, """
            {"subscription":{"id":1,"state":"active","reference":"r","product_price_in_cents":2900,"currency":"USD",
             "next_assessment_at":"2027-01-31T17:17:00+05:00","customer":{"id":7},"product":{"handle":"basic","name":"Basic"}}}
            """);

        var created = await CreateGateway().CreateSubscriptionAsync(new NewSubscription(7, "basic", "r"));

        Assert.Equal(29m, created.Price);
        Assert.Equal(7, created.CustomerId);
        Assert.Equal(new DateTimeOffset(2027, 1, 31, 17, 17, 0, TimeSpan.FromHours(5)), created.NextBillingDate);
        var request = Assert.Single(_handler.Requests);
        Assert.Equal(("POST", "https://acme.chargify.com/subscriptions.json"), (request.Method, request.Url));
        Assert.Equal("""{"subscription":{"product_handle":"basic","customer_id":7,"payment_collection_method":"remittance","reference":"r"}}""",
            request.Body);
    }

    [Fact]
    public async Task EncodesReferencesAndTreatsNotFoundAsAbsent()
    {
        _handler.Returns(HttpStatusCode.NotFound);

        Assert.Null(await CreateGateway().FindCustomerAsync("eshop:a+b@example.com"));

        Assert.Equal("https://acme.chargify.com/customers/lookup.json?reference=eshop%3Aa%2Bb%40example.com",
            _handler.Requests[0].Url);
    }

    [Fact]
    public async Task ReportsValidationErrorsAsRejections()
    {
        _handler.Returns(HttpStatusCode.UnprocessableEntity,
            """{"errors":["No payment method was on file for the $299.00 balance"]}""");

        var ex = await Assert.ThrowsAsync<BillingRejectedException>(
            () => CreateGateway().CreateSubscriptionAsync(new NewSubscription(7, "pro", "r")));

        Assert.Equal("No payment method was on file for the $299.00 balance", Assert.Single(ex.Errors));
    }

    [Fact]
    public async Task RetriesThrottledReads()
    {
        _handler.Returns(HttpStatusCode.TooManyRequests)
            .Returns(HttpStatusCode.OK, """{"customer":{"id":7,"reference":"r"}}""");

        var customer = await CreateGateway().FindCustomerAsync("r");

        Assert.Equal(7, customer!.Id);
        Assert.Equal(2, _handler.Requests.Count);
    }

    [Fact]
    public async Task GivesUpOnReadsAfterThreeAttempts()
    {
        _handler.Returns(HttpStatusCode.BadGateway).Returns(HttpStatusCode.BadGateway).Returns(HttpStatusCode.BadGateway);

        await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateGateway().FindCustomerAsync("r"));
        Assert.Equal(3, _handler.Requests.Count);
    }

    [Fact]
    public async Task NeverRepeatsAWrite()
    {
        _handler.Returns(HttpStatusCode.ServiceUnavailable);

        await Assert.ThrowsAsync<BillingUnavailableException>(
            () => CreateGateway().CreateSubscriptionAsync(new NewSubscription(7, "pro", "r")));
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task IsUnavailableAndSilentOnTheWireWhenNotConfigured()
    {
        var gateway = CreateGateway(new MaxioOptions());

        await Assert.ThrowsAsync<BillingUnavailableException>(() => gateway.FindCustomerAsync("r"));
        await Assert.ThrowsAsync<BillingUnavailableException>(() => gateway.ListPlansAsync());
        Assert.Empty(_handler.Requests);
    }
}
