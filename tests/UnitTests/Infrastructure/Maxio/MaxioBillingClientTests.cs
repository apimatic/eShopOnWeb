using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.Infrastructure.Maxio.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

/// <summary>
/// Verifies the Maxio client against the authoritative OpenAPI spec (maxio-spec/): request
/// URLs/shapes, Basic-auth scheme, response envelope parsing, and error-model handling.
/// No network is involved — a stub <see cref="HttpMessageHandler"/> stands in for Maxio.
/// </summary>
public class MaxioBillingClientTests
{
    private const string TestApiKey = "unit-test-api-key";

    private sealed class StubHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();
        public List<string> RequestBodies { get; } = new();
        public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; set; } =
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            RequestBodies.Add(request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken));
            return Responder(request);
        }
    }

    private static (MaxioBillingClient Client, StubHandler Handler) CreateClient(MaxioOptions? options = null)
    {
        options ??= new MaxioOptions { ApiKey = TestApiKey, Subdomain = "acme" };
        var handler = new StubHandler();
        var httpClient = new HttpClient(handler);
        MaxioHttpClientSetup.Configure(httpClient, options);
        var client = new MaxioBillingClient(httpClient, NullLogger<MaxioBillingClient>.Instance);
        return (client, handler);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public void SetupDerivesBaseUrlFromSubdomainPerSpecServerTemplate()
    {
        var options = new MaxioOptions { ApiKey = TestApiKey, Subdomain = "acme" };

        Assert.Equal("https://acme.chargify.com/", options.ResolveBaseUrl().ToString());
    }

    [Fact]
    public async Task FindCustomerByReferenceRequestsLookupEndpointWithEscapedReference()
    {
        var (client, handler) = CreateClient();
        handler.Responder = _ => Json(HttpStatusCode.OK,
            "{\"customer\":{\"id\":7,\"reference\":\"eshopweb-customer-demo\",\"email\":\"demo@example.com\"}}");

        var customer = await client.FindCustomerByReferenceAsync("eshopweb-customer-demo");

        Assert.NotNull(customer);
        Assert.Equal(7, customer!.Id);
        Assert.Equal("eshopweb-customer-demo", customer.Reference);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://acme.chargify.com/customers/lookup.json?reference=eshopweb-customer-demo",
            request.RequestUri!.ToString());
    }

    [Fact]
    public async Task FindCustomerByReferenceReturnsNullOn404()
    {
        var (client, handler) = CreateClient();
        handler.Responder = _ => Json(HttpStatusCode.NotFound, "{\"errors\":[\"Not Found\"]}");

        var customer = await client.FindCustomerByReferenceAsync("missing-reference");

        Assert.Null(customer);
    }

    [Fact]
    public async Task CreateCustomerSendsSpecShapedBody()
    {
        var (client, handler) = CreateClient();
        handler.Responder = _ => Json(HttpStatusCode.OK, "{\"customer\":{\"id\":8,\"reference\":\"ref-1\"}}");

        var created = await client.CreateCustomerAsync("Demo", "eShopOnWeb", "demo@example.com", "ref-1");

        Assert.Equal(8, created.Id);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://acme.chargify.com/customers.json", request.RequestUri!.ToString());
        Assert.Equal(
            "{\"customer\":{\"first_name\":\"Demo\",\"last_name\":\"eShopOnWeb\",\"email\":\"demo@example.com\",\"reference\":\"ref-1\"}}",
            Assert.Single(handler.RequestBodies));
    }

    [Fact]
    public async Task ListProductsRequestsFamilyScopedEndpointUsingHandlePrefix()
    {
        var (client, handler) = CreateClient();
        handler.Responder = _ => Json(HttpStatusCode.OK,
            "[{\"product\":{\"id\":7126957,\"name\":\"Pro Plan\",\"handle\":\"eshop-pro\",\"price_in_cents\":29900,\"interval\":1,\"interval_unit\":\"month\",\"require_credit_card\":false,\"archived_at\":null}}]");

        var products = await client.ListProductsAsync("test-family");

        var product = Assert.Single(products);
        Assert.Equal("eshop-pro", product.Handle);
        Assert.Equal(29900, product.PriceInCents);
        Assert.Equal("month", product.IntervalUnit);
        Assert.False(product.RequireCreditCard);
        Assert.Null(product.ArchivedAt);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://acme.chargify.com/product_families/handle:test-family/products.json",
            request.RequestUri!.ToString());
    }

    [Fact]
    public async Task ListCustomerSubscriptionsRequestsCustomerScopedEndpoint()
    {
        var (client, handler) = CreateClient();
        handler.Responder = _ => Json(HttpStatusCode.OK,
            "[{\"subscription\":{\"id\":1,\"state\":\"active\"}},{\"subscription\":{\"id\":2,\"state\":\"canceled\"}}]");

        var subscriptions = await client.ListCustomerSubscriptionsAsync(7);

        Assert.Equal(2, subscriptions.Count);
        Assert.Equal("active", subscriptions[0].State);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://acme.chargify.com/customers/7/subscriptions.json", request.RequestUri!.ToString());
    }

    [Fact]
    public async Task CreateSubscriptionSendsSpecShapedBodyAndOmitsNullReference()
    {
        var (client, handler) = CreateClient();
        handler.Responder = _ => Json(HttpStatusCode.Created,
            "{\"subscription\":{\"id\":99,\"state\":\"active\",\"product_price_in_cents\":29900,\"current_period_ends_at\":\"2027-01-22T00:00:00-05:00\",\"product\":{\"id\":7126957,\"handle\":\"eshop-pro\",\"name\":\"Pro Plan\"}}}");

        var subscription = await client.CreateSubscriptionAsync("eshop-pro", 7, "eshopweb-subscription-demo-eshop-pro", null);

        Assert.Equal(99, subscription.Id);
        Assert.Equal("active", subscription.State);
        Assert.Equal(29900, subscription.ProductPriceInCents);
        Assert.NotNull(subscription.CurrentPeriodEndsAt);
        Assert.Equal("eshop-pro", subscription.Product!.Handle);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://acme.chargify.com/subscriptions.json", request.RequestUri!.ToString());
        Assert.Equal(
            "{\"subscription\":{\"product_handle\":\"eshop-pro\",\"customer_id\":7,\"reference\":\"eshopweb-subscription-demo-eshop-pro\"}}",
            Assert.Single(handler.RequestBodies));
    }

    [Fact]
    public async Task CreateSubscriptionWithoutReferenceOmitsTheField()
    {
        var (client, handler) = CreateClient();
        handler.Responder = _ => Json(HttpStatusCode.Created, "{\"subscription\":{\"id\":100,\"state\":\"active\"}}");

        await client.CreateSubscriptionAsync("eshop-pro", 7, null, null);

        Assert.Equal(
            "{\"subscription\":{\"product_handle\":\"eshop-pro\",\"customer_id\":7}}",
            Assert.Single(handler.RequestBodies));
    }

    [Fact]
    public async Task CreateSubscriptionIncludesPaymentCollectionMethodWhenProvided()
    {
        var (client, handler) = CreateClient();
        handler.Responder = _ => Json(HttpStatusCode.Created, "{\"subscription\":{\"id\":101,\"state\":\"active\"}}");

        await client.CreateSubscriptionAsync("eshop-pro", 7, "ref-1", "remittance");

        Assert.Equal(
            "{\"subscription\":{\"product_handle\":\"eshop-pro\",\"customer_id\":7,\"reference\":\"ref-1\",\"payment_collection_method\":\"remittance\"}}",
            Assert.Single(handler.RequestBodies));
    }

    [Fact]
    public async Task GetSiteRequestsSiteEndpointAndParsesArchitectureFields()
    {
        var (client, handler) = CreateClient();
        handler.Responder = _ => Json(HttpStatusCode.OK,
            "{\"site\":{\"id\":93062,\"name\":\"CP EXP 3\",\"relationship_invoicing_enabled\":true,\"default_payment_collection_method\":\"automatic\"}}");

        var site = await client.GetSiteAsync();

        Assert.True(site.RelationshipInvoicingEnabled);
        Assert.Equal("automatic", site.DefaultPaymentCollectionMethod);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://acme.chargify.com/site.json", request.RequestUri!.ToString());
    }

    [Fact]
    public async Task FindSubscriptionByReferenceReturnsNullOn404()
    {
        var (client, handler) = CreateClient();
        handler.Responder = _ => Json(HttpStatusCode.NotFound, "{\"errors\":[\"Not Found\"]}");

        var subscription = await client.FindSubscriptionByReferenceAsync("missing-reference");

        Assert.Null(subscription);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://acme.chargify.com/subscriptions/lookup.json?reference=missing-reference",
            request.RequestUri!.ToString());
    }

    [Fact]
    public async Task NonSuccessStatusThrowsMaxioApiExceptionWithFlattenedListErrors()
    {
        var (client, handler) = CreateClient();
        handler.Responder = _ => Json(HttpStatusCode.UnprocessableEntity,
            "{\"errors\":[\"Product handle: is invalid\",\"Subscription: could not be created.\"]}");

        var ex = await Assert.ThrowsAsync<MaxioApiException>(
            () => client.CreateSubscriptionAsync("nope", 7, "ref", null));

        Assert.Equal(422, ex.StatusCode);
        Assert.Contains("Product handle: is invalid", ex.Errors);
        Assert.Contains("Subscription: could not be created.", ex.Errors);
        Assert.Contains("Product handle: is invalid", ex.Message);
    }

    [Fact]
    public async Task AttributeKeyedErrorBodyIsFlattened()
    {
        var (client, handler) = CreateClient();
        handler.Responder = _ => Json(HttpStatusCode.UnprocessableEntity,
            "{\"errors\":{\"customer\":\"can't be blank\"}}");

        var ex = await Assert.ThrowsAsync<MaxioApiException>(
            () => client.CreateCustomerAsync("A", "B", "c@example.com", "ref"));

        Assert.Equal(422, ex.StatusCode);
        Assert.Contains("can't be blank", ex.Errors);
    }

    [Fact]
    public async Task AuthenticationFailureThrowsWithStatusCode401()
    {
        var (client, handler) = CreateClient();
        handler.Responder = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);

        var ex = await Assert.ThrowsAsync<MaxioApiException>(
            () => client.ListProductsAsync("test-family"));

        Assert.Equal(401, ex.StatusCode);
        Assert.Empty(ex.Errors);
    }

    [Fact]
    public async Task BasicAuthHeaderUsesApiKeyAsUsernameAndPasswordXPerSpec()
    {
        var options = new MaxioOptions { ApiKey = TestApiKey, Subdomain = "acme" };
        var handler = new StubHandler();
        var httpClient = new HttpClient(handler);
        MaxioHttpClientSetup.Configure(httpClient, options);

        var expected = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{TestApiKey}:x"));

        Assert.Equal("Basic", httpClient.DefaultRequestHeaders.Authorization!.Scheme);
        Assert.Equal(expected, httpClient.DefaultRequestHeaders.Authorization.Parameter);
    }

    [Fact]
    public async Task BaseUrlOverrideIsUsedVerbatimIncludingPathPrefix()
    {
        var options = new MaxioOptions
        {
            ApiKey = TestApiKey,
            Subdomain = "ignored-when-baseurl-set",
            BaseUrl = "https://billing.example.com/maxio-api"
        };
        var handler = new StubHandler();
        var httpClient = new HttpClient(handler);
        MaxioHttpClientSetup.Configure(httpClient, options);
        var client = new MaxioBillingClient(httpClient, NullLogger<MaxioBillingClient>.Instance);
        handler.Responder = _ => Json(HttpStatusCode.OK, "{\"customer\":{\"id\":1}}");

        await client.FindCustomerByReferenceAsync("ref-1");

        Assert.Equal("https://billing.example.com/maxio-api/customers/lookup.json?reference=ref-1",
            Assert.Single(handler.Requests).RequestUri!.ToString());
    }

    [Fact]
    public void SetupThrowsConfigurationExceptionWhenApiKeyMissing()
    {
        var options = new MaxioOptions { Subdomain = "acme" };

        var ex = Assert.Throws<MaxioConfigurationException>(() =>
            MaxioHttpClientSetup.Configure(new HttpClient(), options));

        Assert.Contains("Maxio:ApiKey", ex.Message);
    }

    [Fact]
    public void ResolveBaseUrlThrowsWhenNeitherSubdomainNorBaseUrlConfigured()
    {
        var options = new MaxioOptions { ApiKey = TestApiKey };

        var ex = Assert.Throws<MaxioConfigurationException>(() => options.ResolveBaseUrl());

        Assert.Contains("Maxio:Subdomain", ex.Message);
    }

    [Fact]
    public void ResolveBaseUrlPrefersBaseUrlOverride()
    {
        var options = new MaxioOptions
        {
            ApiKey = TestApiKey,
            Subdomain = "acme",
            BaseUrl = "https://billing.example.com/api/v2/"
        };

        Assert.Equal("https://billing.example.com/api/v2/", options.ResolveBaseUrl().ToString());
    }

    [Fact]
    public void ResolveBaseUrlThrowsOnInvalidOverride()
    {
        var options = new MaxioOptions { ApiKey = TestApiKey, BaseUrl = "not-a-uri" };

        Assert.Throws<MaxioConfigurationException>(() => options.ResolveBaseUrl());
    }
}