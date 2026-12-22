using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Maxio;

/// <summary>
/// Unit tests for the Maxio HTTP client and options, driven through a recording
/// stub handler (no network access). Request shapes assert the verified Maxio
/// contract: Basic auth with the API key and literal "x", JSON bodies wrapped in
/// a single root key, and {"errors":[...]} failure bodies.
/// </summary>
[TestClass]
public class MaxioClientTests
{
    private sealed class RecordedCall
    {
        public HttpMethod Method { get; init; } = HttpMethod.Get;
        public string Uri { get; init; } = string.Empty;
        public string? Body { get; init; }
        public string? Authorization { get; init; }
        public string? Accept { get; init; }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public List<RecordedCall> Calls { get; } = new();
        public Queue<HttpResponseMessage> Responses { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : null;

            Calls.Add(new RecordedCall
            {
                Method = request.Method,
                Uri = request.RequestUri!.ToString(),
                Body = body,
                Authorization = request.Headers.Authorization?.ToString(),
                Accept = string.Join(",", request.Headers.Accept.Select(a => a.MediaType?.ToString()))
            });

            return Responses.Dequeue();
        }
    }

    private static (MaxioClient Client, StubHandler Handler) CreateClient(MaxioOptions? options = null)
    {
        var handler = new StubHandler();
        var httpClient = new HttpClient(handler);
        var resolvedOptions = options ?? new MaxioOptions { ApiKey = "test-api-key", Subdomain = "test-site" };
        var client = new MaxioClient(
            httpClient,
            Options.Create(resolvedOptions),
            NullLogger<MaxioClient>.Instance,
            new MemoryCache(new MemoryCacheOptions()));
        return (client, handler);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    // --- Options / base address ---

    [TestMethod]
    public void ClientRequiresApiKey()
    {
        Assert.ThrowsException<InvalidOperationException>(
            () => CreateClient(new MaxioOptions { Subdomain = "test-site" }));
    }

    [TestMethod]
    public void BaseUrlOverrideWinsAndTrimsTrailingSlash()
    {
        var options = new MaxioOptions { ApiKey = "k", Subdomain = "ignored", BaseUrl = "https://custom.example.com/api/" };
        Assert.AreEqual("https://custom.example.com/api", options.ResolveBaseUrl());
    }

    [TestMethod]
    public void UsEnvironmentDerivesChargifyHost()
    {
        var options = new MaxioOptions { ApiKey = "k", Subdomain = "test-site-1" };
        Assert.AreEqual("https://test-site-1.chargify.com", options.ResolveBaseUrl());
    }

    [TestMethod]
    public void EuEnvironmentDerivesEbillingHost()
    {
        var options = new MaxioOptions { ApiKey = "k", Subdomain = "test-site-1", Environment = "eu" };
        Assert.AreEqual("https://test-site-1.ebilling.maxio.com", options.ResolveBaseUrl());
    }

    [TestMethod]
    public void MissingConfigurationThrows()
    {
        Assert.ThrowsException<InvalidOperationException>(() => new MaxioOptions { ApiKey = "k" }.ResolveBaseUrl());
    }

    // --- Authentication ---

    [TestMethod]
    public async Task RequestsUseBasicAuthWithApiKeyAndLiteralX()
    {
        var (client, handler) = CreateClient();
        handler.Responses.Enqueue(Json(HttpStatusCode.OK, "{\"site\":{\"currency\":\"USD\"}}"));

        await client.GetSiteCurrencyAsync();

        var expected = "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-api-key:x"));
        Assert.AreEqual(expected, handler.Calls.Single().Authorization);
        StringAssert.Contains(handler.Calls.Single().Accept, "application/json");
    }

    // --- Site currency ---

    [TestMethod]
    public async Task GetSiteCurrencyParsesEnvelope()
    {
        var (client, handler) = CreateClient();
        handler.Responses.Enqueue(Json(HttpStatusCode.OK, "{\"site\":{\"id\":1,\"currency\":\"EUR\"}}"));

        var currency = await client.GetSiteCurrencyAsync();

        Assert.AreEqual("EUR", currency);
        StringAssert.Contains(handler.Calls.Single().Uri, "/site.json");
    }

    [TestMethod]
    public async Task GetSiteCurrencyIsCached()
    {
        var (client, handler) = CreateClient();
        handler.Responses.Enqueue(Json(HttpStatusCode.OK, "{\"site\":{\"currency\":\"USD\"}}"));

        await client.GetSiteCurrencyAsync();
        await client.GetSiteCurrencyAsync();

        Assert.AreEqual(1, handler.Calls.Count);
    }

    // --- Products ---

    [TestMethod]
    public async Task ListProductsUsesHandlePrefixedPathAndParsesEnvelope()
    {
        var (client, handler) = CreateClient();
        handler.Responses.Enqueue(Json(HttpStatusCode.OK,
            "[{\"product\":{\"id\":7126957,\"handle\":\"eshop-pro\",\"name\":\"Pro Plan\",\"price_in_cents\":29900,\"interval\":1,\"interval_unit\":\"month\"}}]"));

        var products = await client.ListProductsAsync("test-family");

        var call = handler.Calls.Single();
        StringAssert.Contains(call.Uri, "/product_families/handle:test-family/products.json");
        Assert.AreEqual(1, products.Count);
        Assert.AreEqual(7126957, products[0].Id);
        Assert.AreEqual("eshop-pro", products[0].Handle);
        Assert.AreEqual(29900, products[0].PriceInCents);
    }

    // --- Customers ---

    [TestMethod]
    public async Task FindCustomerByReferenceReturnsCustomerOnHit()
    {
        var (client, handler) = CreateClient();
        handler.Responses.Enqueue(Json(HttpStatusCode.OK,
            "{\"customer\":{\"id\":100430291,\"reference\":\"user-guid\",\"email\":\"a@b.com\"}}"));

        var customer = await client.FindCustomerByReferenceAsync("user-guid");

        StringAssert.Contains(handler.Calls.Single().Uri, "/customers/lookup.json?reference=user-guid");
        Assert.IsNotNull(customer);
        Assert.AreEqual(100430291, customer!.Id);
        Assert.AreEqual("user-guid", customer.Reference);
    }

    [TestMethod]
    public async Task FindCustomerByReferenceReturnsNullOn404()
    {
        var (client, handler) = CreateClient();
        handler.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.NotFound));

        var customer = await client.FindCustomerByReferenceAsync("missing");

        Assert.IsNull(customer);
    }

    [TestMethod]
    public async Task CreateCustomerPostsWrappedBody()
    {
        var (client, handler) = CreateClient();
        handler.Responses.Enqueue(Json(HttpStatusCode.OK, "{\"customer\":{\"id\":1,\"reference\":\"r1\"}}"));

        await client.CreateCustomerAsync(new NewMaxioCustomer
        {
            FirstName = "demo",
            LastName = "user",
            Email = "demo@example.com",
            Reference = "r1"
        });

        var call = handler.Calls.Single();
        Assert.AreEqual(HttpMethod.Post, call.Method);
        StringAssert.Contains(call.Uri, "/customers.json");
        StringAssert.Contains(call.Body!, "\"reference\":\"r1\"");
        StringAssert.Contains(call.Body!, "\"first_name\":\"demo\"");
    }

    [TestMethod]
    public async Task CreateCustomerThrowsWithMaxioErrorsOn422()
    {
        var (client, handler) = CreateClient();
        handler.Responses.Enqueue(Json((HttpStatusCode)422,
            "{\"errors\":[\"Reference: must be unique - that value has been taken.\"]}"));

        var ex = await Assert.ThrowsExceptionAsync<MaxioApiException>(
            () => client.CreateCustomerAsync(new NewMaxioCustomer { FirstName = "a", LastName = "b", Reference = "r1" }));

        Assert.AreEqual(422, ex.StatusCode);
        CollectionAssert.Contains(ex.Errors.ToList(), "Reference: must be unique - that value has been taken.");
        StringAssert.Contains(ex.Message, "must be unique");
    }

    // --- Subscriptions ---

    [TestMethod]
    public async Task CreateSubscriptionPostsVerifiedRequestShape()
    {
        var (client, handler) = CreateClient();
        handler.Responses.Enqueue(Json((HttpStatusCode)201,
            "{\"subscription\":{\"id\":95843357,\"state\":\"active\",\"product\":{\"id\":7126957,\"handle\":\"eshop-pro\"}}}"));

        var subscription = await client.CreateSubscriptionAsync(new NewMaxioSubscription
        {
            CustomerId = 100430291,
            ProductHandle = "eshop-pro",
            PaymentCollectionMethod = "remittance"
        });

        var call = handler.Calls.Single();
        Assert.AreEqual(HttpMethod.Post, call.Method);
        StringAssert.Contains(call.Uri, "/subscriptions.json");
        StringAssert.Contains(call.Body!, "\"customer_id\":100430291");
        StringAssert.Contains(call.Body!, "\"product_handle\":\"eshop-pro\"");
        StringAssert.Contains(call.Body!, "\"payment_collection_method\":\"remittance\"");
        Assert.IsFalse(call.Body!.Contains("product_id"), "Null product_id must be omitted.");

        Assert.AreEqual(95843357, subscription.Id);
        Assert.AreEqual("active", subscription.State);
    }

    [TestMethod]
    public async Task ListCustomerSubscriptionsParsesArrayEnvelope()
    {
        var (client, handler) = CreateClient();
        handler.Responses.Enqueue(Json(HttpStatusCode.OK,
            "[{\"subscription\":{\"id\":1,\"state\":\"active\",\"product\":{\"id\":9,\"handle\":\"eshop-pro\"}}}]"));

        var subscriptions = await client.ListCustomerSubscriptionsAsync(123);

        StringAssert.Contains(handler.Calls.Single().Uri, "/customers/123/subscriptions.json");
        Assert.AreEqual(1, subscriptions.Count);
        Assert.AreEqual("active", subscriptions[0].State);
        Assert.AreEqual("eshop-pro", subscriptions[0].Product!.Handle);
    }
}