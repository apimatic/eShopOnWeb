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
    private readonly StubHandler _handler = new();
    private readonly MaxioOptions _options = new()
    {
        ApiKey = "test-key",
        Subdomain = "acme",
        ProductFamilyHandle = "plans"
    };

    private MaxioBillingGateway Gateway() => new(new HttpClient(_handler), Options.Create(_options),
        NullLogger<MaxioBillingGateway>.Instance);

    [Fact]
    public async Task DerivesBaseAddressFromSubdomain()
    {
        _handler.Respond(HttpStatusCode.OK, "[]");

        await Gateway().ListPlansAsync();

        Assert.Equal("https://acme.chargify.com/product_families/handle:plans/products.json?page=1&per_page=200",
            _handler.LastUri);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:X")), _handler.LastAuthorization);
    }

    [Theory]
    [InlineData("http://localhost:9999/billing/v1")]
    [InlineData("http://localhost:9999/billing/v1/")]
    public async Task UsesBaseUrlOverrideIncludingItsPath(string baseUrl)
    {
        _options.BaseUrl = baseUrl;
        _handler.Respond(HttpStatusCode.OK, """{"customer":{"id":7}}""");

        var id = await Gateway().FindCustomerIdAsync("a+b@example.com");

        Assert.Equal(7, id);
        Assert.Equal("http://localhost:9999/billing/v1/customers/lookup.json?reference=a%2Bb%40example.com", _handler.LastUri);
    }

    [Fact]
    public async Task ReadsPlansAndSkipsArchivedOnes()
    {
        _handler.Respond(HttpStatusCode.OK, """
            [{"product":{"handle":"pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false}},
             {"product":{"handle":"old","name":"Old","price_in_cents":100,"interval":1,"interval_unit":"month","archived_at":"2026-01-01T00:00:00Z"}}]
            """);

        var plan = Assert.Single(await Gateway().ListPlansAsync());

        Assert.Equal(("pro", 29900L, "month"), (plan.Handle, plan.PriceInCents, plan.IntervalUnit));
    }

    [Fact]
    public async Task SendsRemittanceSignupWithReference()
    {
        _handler.Respond(HttpStatusCode.Created,
            """{"subscription":{"id":5,"state":"active","product_price_in_cents":2900,"product":{"handle":"basic","name":"Basic"}}}""");

        await Gateway().CreateSubscriptionAsync(42, "basic", "ref:basic:1");

        Assert.Equal(
            """{"subscription":{"product_handle":"basic","customer_id":42,"reference":"ref:basic:1","payment_collection_method":"remittance"}}""",
            _handler.LastBody);
    }

    [Fact]
    public async Task ReportsMissingCustomerAsNull()
    {
        _handler.Respond(HttpStatusCode.NotFound, "");

        Assert.Null(await Gateway().FindCustomerIdAsync("nobody"));
    }

    [Fact]
    public async Task RecognisesTakenReference()
    {
        _handler.Respond(HttpStatusCode.UnprocessableEntity,
            """{"errors":["Reference: must be unique - that value has been taken."]}""");

        await Assert.ThrowsAsync<BillingReferenceTakenException>(
            () => Gateway().CreateSubscriptionAsync(1, "basic", "ref"));
    }

    [Fact]
    public async Task PassesBusinessRejectionOnToCaller()
    {
        _handler.Respond(HttpStatusCode.UnprocessableEntity, """{"errors":["No payment method was on file."]}""");

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(
            () => Gateway().CreateSubscriptionAsync(1, "basic", "ref"));

        Assert.Equal("No payment method was on file.", exception.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, typeof(BillingUnavailableException))]
    [InlineData(HttpStatusCode.InternalServerError, typeof(BillingUnavailableException))]
    [InlineData(HttpStatusCode.Unauthorized, typeof(BillingProviderException))]
    [InlineData(HttpStatusCode.UnprocessableEntity, typeof(BillingProviderException))]
    public async Task TranslatesFailedReads(HttpStatusCode status, Type expected)
    {
        _handler.Respond(status, "");

        var exception = await Record.ExceptionAsync(() => Gateway().ListPlansAsync());

        Assert.IsType(expected, exception);
    }

    [Fact]
    public async Task TreatsNetworkFailureAsUnavailable()
    {
        _handler.Fail(new HttpRequestException("refused"));

        await Assert.ThrowsAsync<BillingUnavailableException>(() => Gateway().ListPlansAsync());
    }

    [Fact]
    public async Task MakesNoCallWhenNotConfigured()
    {
        _options.ApiKey = null;

        await Assert.ThrowsAsync<BillingConfigurationException>(() => Gateway().ListPlansAsync());

        Assert.Null(_handler.LastUri);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private Func<HttpResponseMessage> _respond = () => new HttpResponseMessage(HttpStatusCode.OK);

        public string? LastUri { get; private set; }
        public string? LastAuthorization { get; private set; }
        public string? LastBody { get; private set; }

        public void Respond(HttpStatusCode status, string body) => _respond = () =>
            new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        public void Fail(Exception exception) => _respond = () => throw exception;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri!.AbsoluteUri;
            LastAuthorization = request.Headers.Authorization?.ToString();
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return _respond();
        }
    }
}
