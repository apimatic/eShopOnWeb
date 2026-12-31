using System.Net;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private readonly StubHandler _maxio = new();
    private readonly MaxioSettings _settings = new()
    {
        ApiKey = "test-key",
        Subdomain = "acme",
        ProductFamilyHandle = "family"
    };

    private MaxioBillingGateway Gateway() => new(new HttpClient(_maxio), Options.Create(_settings),
        Substitute.For<IAppLogger<MaxioBillingGateway>>());

    [Fact]
    public async Task DerivesTheAddressFromTheSubdomainAndAuthenticates()
    {
        _maxio.Reply(HttpStatusCode.OK, "[]");

        await Gateway().ListPlansAsync();

        var request = _maxio.Requests.Single();
        Assert.Equal("https://acme.chargify.com/product_families/handle:family/products.json?page=1&per_page=200", request.Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:x")), request.Authorization);
    }

    [Fact]
    public async Task UsesTheBaseUrlOverrideIncludingItsPath()
    {
        _settings.BaseUrl = "http://localhost:9999/maxio/";
        _settings.Subdomain = null;
        _maxio.Reply(HttpStatusCode.NotFound);

        await Gateway().FindCustomerAsync("a b");

        Assert.Equal("http://localhost:9999/maxio/customers/lookup.json?reference=a%20b", _maxio.Requests.Single().Url);
    }

    [Fact]
    public async Task ReadsEveryPageOfPlansAndSkipsArchivedOnes()
    {
        string Product(int i, string archived = "null") =>
            $$$"""{"product":{"handle":"p{{{i}}}","name":"P","price_in_cents":100,"interval":1,"interval_unit":"month","require_credit_card":false,"archived_at":{{{archived}}}}}""";
        _maxio.Reply(HttpStatusCode.OK, "[" + string.Join(",", Enumerable.Range(0, 200).Select(i => Product(i))) + "]");
        _maxio.Reply(HttpStatusCode.OK, "[" + Product(200) + "," + Product(201, "\"2026-01-01T00:00:00Z\"") + "]");

        var plans = await Gateway().ListPlansAsync();

        Assert.Equal(201, plans.Count);
        Assert.Contains("page=2", _maxio.Requests[1].Url);
    }

    [Fact]
    public async Task CreatesSubscriptionsOnRemittanceCollection()
    {
        _maxio.Reply(HttpStatusCode.Created, """
            {"subscription":{"id":7,"state":"active","reference":"r","currency":"USD","product_price_in_cents":2900,
             "next_assessment_at":"2027-01-31T20:44:32+05:00",
             "product":{"handle":"basic","name":"Basic","interval":1,"interval_unit":"month"},"customer":{"id":5}}}
            """);

        var subscription = await Gateway().CreateSubscriptionAsync(5, "basic", "r");

        Assert.Equal("""{"subscription":{"product_handle":"basic","customer_id":5,"reference":"r","payment_collection_method":"remittance"}}""",
            _maxio.Requests.Single().Body);
        Assert.Equal((7L, 5L, 2900L), (subscription.Id, subscription.CustomerId, subscription.PriceInCents));
        Assert.Equal(DateTimeOffset.Parse("2027-01-31T20:44:32+05:00"), subscription.NextBillingAt);
    }

    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity, """{"errors":["Reference: must be unique - that value has been taken."]}""", BillingError.Conflict)]
    [InlineData(HttpStatusCode.UnprocessableEntity, """{"errors":["No payment method was on file"]}""", BillingError.Rejected)]
    [InlineData(HttpStatusCode.Conflict, """{"errors":["DuplicatePrevention::DuplicateSubmissionError"]}""", BillingError.Conflict)]
    [InlineData(HttpStatusCode.Unauthorized, "", BillingError.NotConfigured)]
    [InlineData(HttpStatusCode.InternalServerError, "<html/>", BillingError.Unavailable)]
    [InlineData(HttpStatusCode.Created, "not json", BillingError.UnexpectedResponse)]
    public async Task ClassifiesFailedWritesAndNeverResendsThem(HttpStatusCode status, string body, BillingError expected)
    {
        _maxio.Reply(status, body);

        var ex = await Assert.ThrowsAsync<BillingException>(() => Gateway().CreateSubscriptionAsync(5, "basic", "r"));

        Assert.Equal(expected, ex.Error);
        Assert.Single(_maxio.Requests);
    }

    [Fact]
    public async Task RetriesReadsOnTransientFailures()
    {
        _maxio.Reply(HttpStatusCode.TooManyRequests);
        _maxio.Reply(HttpStatusCode.OK, """{"customer":{"id":3}}""");

        var customer = await Gateway().FindCustomerAsync("ref");

        Assert.Equal(3, customer!.Id);
        Assert.Equal(2, _maxio.Requests.Count);
    }

    [Theory]
    [InlineData(null, "acme", null)]
    [InlineData("key", "evil.example.com/", null)]
    [InlineData("key", null, null)]
    [InlineData("key", "acme", "not a url")]
    public async Task SendsNothingWhenMisconfigured(string? apiKey, string? subdomain, string? baseUrl)
    {
        _settings.ApiKey = apiKey;
        _settings.Subdomain = subdomain;
        _settings.BaseUrl = baseUrl;

        var ex = await Assert.ThrowsAsync<BillingException>(() => Gateway().ListPlansAsync());

        Assert.Equal(BillingError.NotConfigured, ex.Error);
        Assert.Empty(_maxio.Requests);
    }

    private class StubHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _replies = new();

        public List<(string Url, string? Authorization, string? Body)> Requests { get; } = new();

        public void Reply(HttpStatusCode status, string body = "") => _replies.Enqueue((status, body));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var sent = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(), sent));
            var (status, body) = _replies.Dequeue();
            return new HttpResponseMessage(status) { Content = new StringContent(body), RequestMessage = request };
        }
    }
}
