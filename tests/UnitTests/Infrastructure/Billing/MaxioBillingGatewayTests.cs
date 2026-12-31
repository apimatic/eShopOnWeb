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
    private const string Subscription = """
        {"subscription":{"id":7,"state":"active","reference":"r","product_price_in_cents":29900,"currency":"USD",
        "next_assessment_at":"2027-01-31T23:17:47+05:00","cancel_at_end_of_period":null,"payment_collection_method":"remittance",
        "product":{"handle":"pro","name":"Pro","interval":1,"interval_unit":"month"},"customer":{"id":3}}}
        """;

    private readonly List<(HttpMethod Method, string Url, string? Body)> _requests = new();

    private MaxioBillingGateway CreateGateway(Func<HttpRequestMessage, HttpResponseMessage> respond, MaxioSettings? settings = null)
    {
        settings ??= new MaxioSettings { ApiKey = "test-key", Subdomain = "acme", ProductFamilyHandle = "plans" };
        var client = new HttpClient(new StubHandler(async request =>
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync();
            _requests.Add((request.Method, request.RequestUri!.AbsoluteUri, body));
            return respond(request);
        }))
        { BaseAddress = settings.IsConfigured ? settings.GetBaseAddress() : null };

        return new MaxioBillingGateway(client, Options.Create(settings), NullLogger<MaxioBillingGateway>.Instance);
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Theory]
    [InlineData(null, "https://acme.chargify.com/")]
    [InlineData("http://localhost:9999/proxy", "http://localhost:9999/proxy/")]
    [InlineData("https://acme.ebilling.maxio.com/", "https://acme.ebilling.maxio.com/")]
    public void UsesTheBaseUrlWhenSetAndTheSubdomainOtherwise(string? baseUrl, string expected)
    {
        var settings = new MaxioSettings { Subdomain = "acme", BaseUrl = baseUrl };

        Assert.Equal(expected, settings.GetBaseAddress().AbsoluteUri);
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("localhost:9999")]
    public void IsNotConfiguredWithAnUnusableBaseUrl(string baseUrl)
    {
        var settings = new MaxioSettings { ApiKey = "test-key", ProductFamilyHandle = "plans", BaseUrl = baseUrl };

        Assert.False(settings.IsConfigured);
    }

    [Fact]
    public async Task ReadsEveryPageOfTheConfiguredFamilyAndSkipsArchivedPlans()
    {
        var fullPage = "[" + string.Join(",", Enumerable.Range(0, 200).Select(i =>
            $$$"""{"product":{"handle":"p{{{i}}}","name":"P","price_in_cents":100,"interval":1,"interval_unit":"month"}}""")) + "]";
        var lastPage = """[{"product":{"handle":"old","archived_at":"2026-01-01T00:00:00Z"}},{"product":{"handle":"last","require_credit_card":true}}]""";
        var gateway = CreateGateway(r => Json(r.RequestUri!.Query.Contains("page=1&") ? fullPage : lastPage));

        var plans = await gateway.ListPlansAsync(default);

        Assert.Equal(201, plans.Count);
        Assert.True(plans[^1].RequiresPaymentMethod);
        Assert.Equal("https://acme.chargify.com/product_families/handle:plans/products.json?page=1&per_page=200", _requests[0].Url);
    }

    [Fact]
    public async Task CreatesAnInvoicedSubscription()
    {
        var gateway = CreateGateway(_ => Json(Subscription, HttpStatusCode.Created));

        var result = await gateway.CreateSubscriptionAsync(new NewBillingSubscription(3, "pro", "r"), default);

        Assert.Equal(
            """{"subscription":{"product_handle":"pro","customer_id":3,"reference":"r","payment_collection_method":"remittance"}}""",
            _requests.Single().Body);
        Assert.Equal((7L, 3L, "pro", 29900L, "USD", "active"),
            (result.Id, result.CustomerId, result.PlanHandle, result.PriceInCents, result.Currency, result.State));
        Assert.Equal(DateTimeOffset.Parse("2027-01-31T23:17:47+05:00"), result.NextBillingAt);
    }

    [Fact]
    public async Task ReturnsNullWhenALookupFindsNothing()
    {
        var gateway = CreateGateway(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        Assert.Null(await gateway.FindCustomerByReferenceAsync("eshoponweb:a+b@example.com", default));
        Assert.EndsWith("customers/lookup.json?reference=eshoponweb%3Aa%2Bb%40example.com", _requests.Single().Url);
    }

    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity, BillingError.Rejected)]
    [InlineData(HttpStatusCode.Unauthorized, BillingError.NotConfigured)]
    [InlineData(HttpStatusCode.TooManyRequests, BillingError.Unavailable)]
    [InlineData(HttpStatusCode.InternalServerError, BillingError.Unavailable)]
    public async Task TranslatesFailures(HttpStatusCode status, BillingError expected)
    {
        var gateway = CreateGateway(_ => Json("""{"errors":["Reference: must be unique - that value has been taken."]}""", status));

        var ex = await Assert.ThrowsAsync<BillingException>(
            () => gateway.CreateSubscriptionAsync(new NewBillingSubscription(3, "pro", "r"), default));

        Assert.Equal(expected, ex.Error);
    }

    [Fact]
    public async Task ReportsTimeoutsAsUnavailable()
    {
        var gateway = CreateGateway(_ => throw new TaskCanceledException());

        var ex = await Assert.ThrowsAsync<BillingException>(() => gateway.ListSubscriptionsAsync(3, default));

        Assert.Equal(BillingError.Unavailable, ex.Error);
    }

    [Fact]
    public async Task SendsNothingWhenNotConfigured()
    {
        var gateway = CreateGateway(_ => Json("[]"), new MaxioSettings());

        var ex = await Assert.ThrowsAsync<BillingException>(() => gateway.ListPlansAsync(default));

        Assert.Equal(BillingError.NotConfigured, ex.Error);
        Assert.Empty(_requests);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _respond;

        public StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            _respond(request);
    }
}
