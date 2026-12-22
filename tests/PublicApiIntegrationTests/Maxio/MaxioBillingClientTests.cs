using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Maxio;

/// <summary>
/// Unit tests for <see cref="MaxioBillingClient"/> using a stubbed HTTP handler.
/// The canned payloads mirror the shapes verified against the live Maxio sandbox.
/// </summary>
[TestClass]
public class MaxioBillingClientTests
{
    private const string TestApiKey = "test-api-key";

    private const string CustomerJson = """
        {"customer":{"first_name":"Verify","last_name":"Run","email":"verify@example.com",
        "organization":"eShopOnWeb","reference":"eshop-user-abc","id":100434824,
        "created_at":"2026-12-23T00:13:48+05:00","updated_at":"2026-12-23T00:13:48+05:00"}}
        """;

    private const string SubscriptionJson = """
        {"subscription":{"id":95847855,"state":"active","reference":"eshop-sub-abc-eshop-pro",
        "balance_in_cents":29900,"product_price_in_cents":29900,"currency":"USD",
        "payment_collection_method":"remittance",
        "current_period_started_at":"2026-12-23T00:13:59+05:00",
        "current_period_ends_at":"2027-01-23T00:13:59+05:00",
        "next_assessment_at":"2027-01-23T00:13:59+05:00",
        "created_at":"2026-12-23T00:13:59+05:00","activated_at":"2026-12-23T00:14:00+05:00",
        "customer":{"id":100434824,"reference":"eshop-user-abc","email":"verify@example.com"},
        "product":{"id":7130995,"name":"Pro Plan","handle":"eshop-pro","price_in_cents":29900,
        "interval":1,"interval_unit":"month"}}}
        """;

    private static readonly string DuplicateReferenceErrorJson =
        """{"errors":["Reference: must be unique - that value has been taken."]}""";

    // --- Options / base URI resolution ---

    [TestMethod]
    public void ResolveBaseUri_DerivesChargifyHostFromSubdomain()
    {
        var options = new MaxioOptions { Subdomain = "test-site", ApiKey = TestApiKey };

        Assert.AreEqual("https://test-site.chargify.com/", options.ResolveBaseUri().ToString());
    }

    [TestMethod]
    public void ResolveBaseUri_UsesBaseUrlOverrideVerbatim()
    {
        var withSlash = new MaxioOptions { BaseUrl = "https://billing.example.test/ab", ApiKey = TestApiKey };
        var withoutSlash = new MaxioOptions { BaseUrl = "https://billing.example.test/ab/", ApiKey = TestApiKey };

        Assert.AreEqual("https://billing.example.test/ab/", withSlash.ResolveBaseUri().ToString());
        Assert.AreEqual("https://billing.example.test/ab/", withoutSlash.ResolveBaseUri().ToString());
    }

    [TestMethod]
    public void ResolveBaseUri_ThrowsWhenUnconfigured()
    {
        Assert.ThrowsException<InvalidOperationException>(() => new MaxioOptions().ResolveBaseUri());
    }

    [TestMethod]
    public void Constructor_ThrowsWhenApiKeyMissing()
    {
        var options = Options.Create(new MaxioOptions { Subdomain = "test-site" });

        Assert.ThrowsException<InvalidOperationException>(
            () => new MaxioBillingClient(new HttpClient(), options, NullLogger<MaxioBillingClient>.Instance));
    }

    // --- Customers ---

    [TestMethod]
    public async Task FindCustomerByReference_ParsesCustomer()
    {
        var (client, handler) = CreateClient(_ => Json(HttpStatusCode.OK, CustomerJson));

        var customer = await client.FindCustomerByReferenceAsync("eshop-user-abc");

        Assert.IsNotNull(customer);
        Assert.AreEqual(100434824, customer.Id);
        Assert.AreEqual("eshop-user-abc", customer.Reference);
        Assert.AreEqual("verify@example.com", customer.Email);
        Assert.AreEqual("customers/lookup.json?reference=eshop-user-abc", handler.Requests.Single().RequestUri!.PathAndQuery.TrimStart('/'));
    }

    [TestMethod]
    public async Task FindCustomerByReference_ReturnsNullOn404()
    {
        var (client, _) = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") });

        var customer = await client.FindCustomerByReferenceAsync("missing");

        Assert.IsNull(customer);
    }

    [TestMethod]
    public async Task CreateCustomer_SendsBasicAuthUniquenessTokenAndDraftFields()
    {
        var (client, handler) = CreateClient(_ => Json(HttpStatusCode.Created, CustomerJson));

        var customer = await client.CreateCustomerAsync(new MaxioCustomerDraft
        {
            Reference = "eshop-user-abc",
            Email = "verify@example.com",
            FirstName = "Verify",
            LastName = "Run",
            Organization = "eShopOnWeb",
        });

        var request = handler.Requests.Single();
        Assert.AreEqual(HttpMethod.Post, request.Method);
        Assert.AreEqual("customers.json", request.RequestUri!.AbsolutePath.TrimStart('/'));
        Assert.AreEqual(
            "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{TestApiKey}:X")),
            request.Headers.Authorization!.ToString());

        var body = handler.RequestBodies.Single();
        StringAssert.Contains( body,"\"reference\":\"eshop-user-abc\"");
        StringAssert.Contains( body,"\"first_name\":\"Verify\"");
        StringAssert.Contains( body,"\"last_name\":\"Run\"");
        Assert.IsTrue(Guid.TryParse(ExtractUniquenessToken(body), out _), "uniqueness_token should be a GUID.");

        Assert.AreEqual(100434824, customer.Id);
    }

    [TestMethod]
    public async Task CreateCustomer_ThrowsWithErrorsOn422()
    {
        var (client, _) = CreateClient(_ => Json(HttpStatusCode.UnprocessableEntity, DuplicateReferenceErrorJson));

        var exception = await Assert.ThrowsExceptionAsync<MaxioApiException>(() => client.CreateCustomerAsync(new MaxioCustomerDraft
        {
            Reference = "eshop-user-abc",
            FirstName = "Verify",
            LastName = "Run",
        }));

        Assert.AreEqual(422, exception.StatusCode);
        Assert.AreEqual("Reference: must be unique - that value has been taken.", exception.Errors.Single());
    }

    [TestMethod]
    public async Task EnsureCustomer_CreatesWhenNotFound()
    {
        var (client, handler) = CreateClient(
            _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") },
            _ => Json(HttpStatusCode.Created, CustomerJson));

        var customer = await client.EnsureCustomerAsync(new MaxioCustomerDraft
        {
            Reference = "eshop-user-abc",
            FirstName = "Verify",
            LastName = "Run",
        });

        Assert.AreEqual(2, handler.Requests.Count);
        Assert.AreEqual(100434824, customer.Id);
    }

    [TestMethod]
    public async Task EnsureCustomer_ReturnsExistingWithoutCreating()
    {
        var (client, handler) = CreateClient(_ => Json(HttpStatusCode.OK, CustomerJson));

        var customer = await client.EnsureCustomerAsync(new MaxioCustomerDraft
        {
            Reference = "eshop-user-abc",
            FirstName = "Verify",
            LastName = "Run",
        });

        Assert.AreEqual(1, handler.Requests.Count);
        Assert.AreEqual(HttpMethod.Get, handler.Requests.Single().Method);
        Assert.AreEqual(100434824, customer.Id);
    }

    [TestMethod]
    public async Task EnsureCustomer_ReReadsCustomerWhenCreateLosesRace()
    {
        var (client, handler) = CreateClient(
            _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") }, // lookup: missing
            _ => Json(HttpStatusCode.UnprocessableEntity, DuplicateReferenceErrorJson),               // create: duplicate
            _ => Json(HttpStatusCode.OK, CustomerJson));                                              // lookup: won by race

        var customer = await client.EnsureCustomerAsync(new MaxioCustomerDraft
        {
            Reference = "eshop-user-abc",
            FirstName = "Verify",
            LastName = "Run",
        });

        Assert.AreEqual(3, handler.Requests.Count);
        Assert.AreEqual(100434824, customer.Id);
    }

    // --- Catalog ---

    [TestMethod]
    public async Task ListProducts_PaginatesUntilShortPage()
    {
        var (client, handler) = CreateClient(
            _ => Json(HttpStatusCode.OK, ProductListJson(count: 200)),
            _ => Json(HttpStatusCode.OK, ProductListJson(count: 1)));

        var products = await client.ListProductsAsync("test-family");

        Assert.AreEqual(201, products.Count);
        Assert.AreEqual(2, handler.Requests.Count);
        StringAssert.Contains( handler.Requests[0].RequestUri!.PathAndQuery,"product_families/handle:test-family/products.json?per_page=200&page=1");
        StringAssert.Contains( handler.Requests[1].RequestUri!.PathAndQuery,"page=2");
        Assert.AreEqual("Pro Plan", products[0].Name);
        Assert.AreEqual(29900, products[0].PriceInCents);
    }

    [TestMethod]
    public async Task ListProducts_AcceptsNumericIdLocator()
    {
        var (client, handler) = CreateClient(_ => Json(HttpStatusCode.OK, ProductListJson(count: 0)));

        await client.ListProductsAsync("3026729");

        StringAssert.Contains( handler.Requests.Single().RequestUri!.AbsolutePath,"product_families/3026729/products.json");
    }

    [TestMethod]
    public async Task ListComponents_ParsesKindsAndPrices()
    {
        var componentJson = """
            [{"component":{"id":3062732,"name":"API Calls","handle":"api-call","kind":"metered_component",
            "pricing_scheme":"per_unit","unit_name":"api call","unit_price":"0.01","taxable":false,"archived":false,
            "product_family_id":3026729}}]
            """;
        var (client, _) = CreateClient(_ => Json(HttpStatusCode.OK, componentJson));

        var components = await client.ListComponentsAsync("handle:test-family");

        var component = components.Single();
        Assert.AreEqual("api-call", component.Handle);
        Assert.AreEqual("metered_component", component.Kind);
        Assert.AreEqual("0.01", component.UnitPrice);
        Assert.IsFalse(component.Archived);
    }

    // --- Subscriptions ---

    [TestMethod]
    public async Task CreateSubscription_SendsExpectedPayloadAndParsesResponse()
    {
        var (client, handler) = CreateClient(_ => Json(HttpStatusCode.Created, SubscriptionJson));

        var subscription = await client.CreateSubscriptionAsync(new MaxioSubscriptionDraft
        {
            ProductHandle = "eshop-pro",
            CustomerId = 100434824,
            Reference = "eshop-sub-abc-eshop-pro",
            Components = new[] { new MaxioComponentAllocation { ComponentId = 3062732, UnitBalance = 100 } },
        });

        var body = handler.RequestBodies.Single();
        StringAssert.Contains( body,"\"product_handle\":\"eshop-pro\"");
        StringAssert.Contains( body,"\"customer_id\":100434824");
        StringAssert.Contains( body,"\"reference\":\"eshop-sub-abc-eshop-pro\"");
        StringAssert.Contains( body,"\"payment_collection_method\":\"remittance\"");
        StringAssert.Contains( body,"\"component_id\":3062732");
        StringAssert.Contains( body,"\"unit_balance\":100");
        Assert.IsTrue(Guid.TryParse(ExtractUniquenessToken(body), out _));

        Assert.AreEqual(95847855, subscription.Id);
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(29900, subscription.ProductPriceInCents);
        Assert.AreEqual("eshop-pro", subscription.Product?.Handle);
        Assert.AreEqual(100434824, subscription.Customer?.Id);
        Assert.AreEqual(new DateTimeOffset(2027, 1, 23, 0, 13, 59, TimeSpan.FromHours(5)), subscription.NextAssessmentAt);
    }

    [TestMethod]
    public async Task FindSubscriptionByReference_ReturnsNullOn404()
    {
        var (client, _) = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") });

        var subscription = await client.FindSubscriptionByReferenceAsync("missing");

        Assert.IsNull(subscription);
    }

    [TestMethod]
    public async Task ListCustomerSubscriptions_UnwrapsEntries()
    {
        var listJson = "[" + SubscriptionJson + "]";
        var (client, handler) = CreateClient(_ => Json(HttpStatusCode.OK, listJson));

        var subscriptions = await client.ListCustomerSubscriptionsAsync(100434824);

        Assert.AreEqual("customers/100434824/subscriptions.json", handler.Requests.Single().RequestUri!.AbsolutePath.TrimStart('/'));
        var subscription = subscriptions.Single();
        Assert.AreEqual(95847855, subscription.Id);
        Assert.AreEqual("active", subscription.State);
    }

    // --- Error mapping ---

    [TestMethod]
    public async Task ServerError_ThrowsMaxioApiException()
    {
        var (client, _) = CreateClient(_ => Json(HttpStatusCode.InternalServerError, """{"errors":["boom"]}"""));

        var exception = await Assert.ThrowsExceptionAsync<MaxioApiException>(
            () => client.ListCustomerSubscriptionsAsync(1));

        Assert.AreEqual(500, exception.StatusCode);
    }

    [TestMethod]
    public async Task Timeout_ThrowsMaxioApiExceptionWithStatus408()
    {
        var (client, _) = CreateClient(_ => throw new TaskCanceledException("timed out"));

        var exception = await Assert.ThrowsExceptionAsync<MaxioApiException>(
            () => client.FindCustomerByReferenceAsync("x"));

        Assert.AreEqual(408, exception.StatusCode);
    }

    // --- Helpers ---

    private static (MaxioBillingClient Client, StubHttpHandler Handler) CreateClient(
        params Func<HttpRequestMessage, HttpResponseMessage>[] responders)
    {
        return CreateClient(new MaxioOptions { ApiKey = TestApiKey, Subdomain = "test" }, responders);
    }

    private static (MaxioBillingClient Client, StubHttpHandler Handler) CreateClient(
        MaxioOptions options, params Func<HttpRequestMessage, HttpResponseMessage>[] responders)
    {
        var handler = new StubHttpHandler(responders);
        var httpClient = new HttpClient(handler);
        var client = new MaxioBillingClient(httpClient, Options.Create(options), NullLogger<MaxioBillingClient>.Instance);
        return (client, handler);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static string ProductListJson(int count)
    {
        var entries = Enumerable.Range(0, count).Select(i =>
            "{\"product\":{\"id\":" + (7000000 + i) +
            ",\"name\":\"Pro Plan\",\"handle\":\"eshop-pro\",\"price_in_cents\":29900," +
            "\"interval\":1,\"interval_unit\":\"month\",\"taxable\":false," +
            "\"require_credit_card\":false,\"archived_at\":null}}");
        return "[" + string.Join(",", entries) + "]";
    }

    private static string ExtractUniquenessToken(string json)
    {
        var start = json.IndexOf("\"uniqueness_token\":\"", StringComparison.Ordinal) + "\"uniqueness_token\":\"".Length;
        var end = json.IndexOf('"', start);
        return json[start..end];
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responders;

        public StubHttpHandler(IEnumerable<Func<HttpRequestMessage, HttpResponseMessage>> responders)
        {
            _responders = new Queue<Func<HttpRequestMessage, HttpResponseMessage>>(responders);
        }

        public List<HttpRequestMessage> Requests { get; } = new();

        public List<string> RequestBodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            RequestBodies.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));

            if (_responders.Count == 0)
            {
                throw new InvalidOperationException("No stubbed response queued for this request.");
            }

            return _responders.Dequeue()(request);
        }
    }
}