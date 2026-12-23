using System.Net;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio.Models;
using Xunit;
using Microsoft.eShopWeb.TestSupport.Maxio;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing.Maxio;

/// <summary>
/// Pins the wire contract of each operation to the Maxio OpenAPI specification: path, query, auth and body.
/// </summary>
public class MaxioClientTests
{
    private readonly MaxioTestHost _host = new();

    [Fact]
    public async Task AuthenticatesWithBasicAuthUsingTheApiKeyAsUserNameAndXAsPassword()
    {
        await _host.Client.ReadSiteAsync();

        var request = Assert.Single(_host.Api.Requests);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-api-key:x")), request.Authorization);
        Assert.Equal("application/json", request.Accept);
    }

    [Fact]
    public async Task ReadSiteCallsGetSiteJson()
    {
        _host.Api.Currency = "EUR";

        var site = await _host.Client.ReadSiteAsync();

        var request = Assert.Single(_host.Api.Requests);
        Assert.Equal((HttpMethod.Get, "/site.json", ""), (request.Method, request.Path, request.Query));
        Assert.Equal("EUR", site.Currency);
    }

    [Fact]
    public async Task ListProductsAddressesTheFamilyByHandleAndPages()
    {
        var products = await _host.Client.ListProductsForProductFamilyAsync("test-family", 2, 50);

        var request = Assert.Single(_host.Api.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("/product_families/handle:test-family/products.json", request.Path);
        Assert.Equal("?page=2&per_page=50", request.Query);
        Assert.Empty(products);
    }

    [Fact]
    public async Task ListProductsEscapesTheHandleAndClampsPerPageToTheSpecMaximum()
    {
        await Assert.ThrowsAsync<MaxioApiException>(() => _host.Client.ListProductsForProductFamilyAsync("a/b ?c", 0, 5000));

        var request = Assert.Single(_host.Api.Requests);
        Assert.Equal("/product_families/handle:a%2Fb%20%3Fc/products.json", request.Path);
        Assert.Equal("?page=1&per_page=200", request.Query);
    }

    [Fact]
    public async Task ListProductsReadsTheProductEnvelope()
    {
        var products = await _host.Client.ListProductsForProductFamilyAsync("test-family", 1, 200);

        Assert.Equal(new[] { "pro", "basic" }, products.Select(product => product.Handle));
        Assert.Equal(29900, products[0].PriceInCents);
        Assert.Equal("month", products[0].IntervalUnit);
        Assert.Equal("test-family", products[0].ProductFamily!.Handle);
    }

    [Fact]
    public async Task ReadCustomerByReferenceEncodesTheReferenceAndTreatsNotFoundAsNoCustomer()
    {
        var customer = await _host.Client.ReadCustomerByReferenceAsync("eshoponweb-buyer:jane+x@example.com");

        var request = Assert.Single(_host.Api.Requests);
        Assert.Equal("/customers/lookup.json", request.Path);
        Assert.Equal("?reference=eshoponweb-buyer%3Ajane%2Bx%40example.com", request.Query);
        Assert.Null(customer);
    }

    [Fact]
    public async Task CreateCustomerPostsTheCreateCustomerRequestSchema()
    {
        var customer = await _host.Client.CreateCustomerAsync(new MaxioCreateCustomer { FirstName = "Jane", LastName = "Doe", Email = "jane@example.com", Reference = "ref-1" });

        var request = Assert.Single(_host.Api.Requests);
        Assert.Equal((HttpMethod.Post, "/customers.json", "application/json"), (request.Method, request.Path, request.ContentType));
        Assert.Equal("""{"customer":{"first_name":"Jane","last_name":"Doe","email":"jane@example.com","reference":"ref-1"}}""", request.Body);
        Assert.True(customer.Id > 0);
        Assert.Equal("ref-1", customer.Reference);

        var found = await _host.Client.ReadCustomerByReferenceAsync("ref-1");
        Assert.Equal(customer.Id, found!.Id);
    }

    [Fact]
    public async Task CreateSubscriptionPostsOnlyTheFieldsItSetsAndReadsTheSubscriptionEnvelope()
    {
        var customer = await _host.Client.CreateCustomerAsync(new MaxioCreateCustomer { FirstName = "Jane", LastName = "Doe", Email = "jane@example.com", Reference = "ref-1" });

        var subscription = await _host.Client.CreateSubscriptionAsync(new MaxioCreateSubscription
        {
            ProductHandle = "pro",
            CustomerId = customer.Id,
            Reference = "sub-ref-1",
            PaymentCollectionMethod = "remittance"
        });

        var request = _host.Api.Requests.Last();
        Assert.Equal((HttpMethod.Post, "/subscriptions.json"), (request.Method, request.Path));
        Assert.Equal("{\"subscription\":{\"product_handle\":\"pro\",\"customer_id\":" + customer.Id + ",\"reference\":\"sub-ref-1\",\"payment_collection_method\":\"remittance\"}}", request.Body);

        Assert.Equal("active", subscription.State);
        Assert.Equal(29900, subscription.ProductPriceInCents);
        Assert.Equal("USD", subscription.Currency);
        Assert.Equal(DateTimeOffset.Parse("2027-01-23T15:40:14+05:00"), subscription.NextAssessmentAt);
        Assert.Equal("pro", subscription.Product!.Handle);
        Assert.Equal(customer.Id, subscription.Customer!.Id);
    }

    [Fact]
    public async Task ListSubscriptionsFiltersByCustomerIdAndFindSubscriptionLooksUpByReference()
    {
        var customer = await _host.Client.CreateCustomerAsync(new MaxioCreateCustomer { FirstName = "Jane", LastName = "Doe", Email = "jane@example.com", Reference = "ref-1" });
        await _host.Client.CreateSubscriptionAsync(new MaxioCreateSubscription { ProductHandle = "pro", CustomerId = customer.Id, Reference = "sub ref/1", PaymentCollectionMethod = "remittance" });

        var listed = await _host.Client.ListSubscriptionsAsync(customer.Id, 1, 200);
        var listRequest = _host.Api.Requests.Last();
        var found = await _host.Client.FindSubscriptionAsync("sub ref/1");
        var findRequest = _host.Api.Requests.Last();
        var missing = await _host.Client.FindSubscriptionAsync("nope");

        Assert.Equal(("/subscriptions.json", $"?page=1&per_page=200&customer_id={customer.Id}"), (listRequest.Path, listRequest.Query));
        Assert.Equal(("/subscriptions/lookup.json", "?reference=sub%20ref%2F1"), (findRequest.Path, findRequest.Query));
        Assert.Equal(Assert.Single(listed).Id, found!.Id);
        Assert.Null(missing);
    }

    [Fact]
    public async Task AnUnprocessableEntityCarriesTheErrorsOfTheErrorListResponse()
    {
        var exception = await Assert.ThrowsAsync<MaxioApiException>(() =>
            _host.Client.CreateCustomerAsync(new MaxioCreateCustomer { FirstName = "", LastName = "Doe", Email = "" }));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, exception.StatusCode);
        Assert.Equal("createCustomer", exception.Operation);
        Assert.Equal(new[] { "First name: cannot be blank.", "Email address: cannot be blank." }, exception.Errors);
        Assert.False(exception.IsTransient);
    }

    [Fact]
    public async Task RejectedCredentialsSurfaceAsUnauthorizedWithoutEchoingTheKey()
    {
        var host = new MaxioTestHost(options: new MaxioOptions { ApiKey = "wrong-key", BaseUrl = FakeMaxioApi.BaseUrl, ProductFamilyHandle = FakeMaxioApi.FamilyHandle });

        var exception = await Assert.ThrowsAsync<MaxioApiException>(() => host.Client.ReadSiteAsync());

        Assert.Equal(HttpStatusCode.Unauthorized, exception.StatusCode);
        Assert.Empty(exception.Errors);
        Assert.DoesNotContain("wrong-key", exception.ToString());
    }

    [Fact]
    public async Task AConnectionFailureIsReportedAsUnreachable()
    {
        _host.Api.FailAfterProcessing = _ => new HttpRequestException("connection reset");

        var exception = await Assert.ThrowsAsync<MaxioUnreachableException>(() => _host.Client.ReadSiteAsync());

        Assert.Equal("readSite", exception.Operation);
    }

    [Fact]
    public async Task APayloadThatDoesNotMatchTheSpecIsAProtocolError()
    {
        _host.Api.Intercept = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>maintenance</html>") };
        await Assert.ThrowsAsync<MaxioProtocolException>(() => _host.Client.ReadSiteAsync());

        _host.Api.Intercept = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        await Assert.ThrowsAsync<MaxioProtocolException>(() => _host.Client.ReadSiteAsync());
    }

    [Fact]
    public async Task CallerCancellationIsNotDisguisedAsAnOutage()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _host.Client.ReadSiteAsync(cancellation.Token));
    }

    [Fact]
    public async Task WithoutConfigurationNoRequestLeavesTheProcess()
    {
        var host = new MaxioTestHost(options: new MaxioOptions());

        await Assert.ThrowsAsync<BillingConfigurationException>(() => host.Client.ReadSiteAsync());

        Assert.Empty(host.Api.Requests);
    }

    [Fact]
    public async Task UsesTheBaseUrlVerbatimIncludingAPathPrefix()
    {
        Uri? requested = null;
        var handler = new CapturingHandler(request => requested = request.RequestUri);
        var client = new MaxioClient(
            new HttpClient(handler),
            new FixedOptions(new MaxioOptions { ApiKey = "k", Subdomain = "ignored", BaseUrl = "http://localhost:9999/gateway/maxio", ProductFamilyHandle = "f" }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<MaxioClient>.Instance);

        await client.ReadSiteAsync();

        Assert.Equal("http://localhost:9999/gateway/maxio/site.json", requested!.AbsoluteUri);
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly Action<HttpRequestMessage> _capture;

        public CapturingHandler(Action<HttpRequestMessage> capture) => _capture = capture;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _capture(request);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"site":{"id":1,"currency":"USD"}}""") });
        }
    }

    private sealed class FixedOptions : Microsoft.Extensions.Options.IOptionsMonitor<MaxioOptions>
    {
        public FixedOptions(MaxioOptions value) => CurrentValue = value;

        public MaxioOptions CurrentValue { get; }

        public MaxioOptions Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<MaxioOptions, string?> listener) => null;
    }
}
