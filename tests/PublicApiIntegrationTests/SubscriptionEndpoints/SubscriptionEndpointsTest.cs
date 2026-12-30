using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Drives the subscription endpoints through the real PublicApi host and the real Maxio SDK, with Maxio replaced by
/// <see cref="MaxioStub"/> at the SDK's HttpClient seam.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private const string Reference = "eshop-demouser@microsoft.com";
    private static readonly MaxioStub Stub = new();
    private static WebApplicationFactory<Program> _factory = null!;

    [ClassInitialize]
    public static void ClassInitialize(TestContext _)
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => Stub)));
    }

    [ClassCleanup]
    public static void ClassCleanup() => _factory.Dispose();

    private static HttpClient Client(bool authenticated = true)
    {
        var client = _factory.CreateClient();
        if (authenticated)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static StringContent Body(object value) =>
        new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadJson(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    /// <summary>A Maxio with the catalog, the site, and the given customer/subscription answers.</summary>
    private static Func<HttpMethod, string, HttpResponseMessage> Maxio(
        Func<HttpMethod, string, HttpResponseMessage?> overrides)
    {
        return (method, path) =>
        {
            var answer = overrides(method, path);
            if (answer is not null) return answer;
            if (method == HttpMethod.Get && path.StartsWith("/product_families/handle:test-family/products.json"))
                return MaxioStub.Json(HttpStatusCode.OK, MaxioStub.ProductsJson);
            if (method == HttpMethod.Get && path == "/site.json")
                return MaxioStub.Json(HttpStatusCode.OK, MaxioStub.SiteJson);
            return MaxioStub.Json(HttpStatusCode.NotFound, """{ "errors": ["not stubbed"] }""");
        };
    }

    // ------------------------------------------------------------------ plans

    [TestMethod]
    public async Task PlansRequireAToken()
    {
        Stub.Reset(Maxio((_, _) => null));
        var response = await Client(authenticated: false).GetAsync("api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task PlansListTheFamilysActiveProducts()
    {
        Stub.Reset(Maxio((_, _) => null));

        var response = await Client().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var json = await ReadJson(response);
        var handles = json.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToArray();
        CollectionAssert.AreEqual(new[] { "eshop-pro", "basic-plan" }, handles); // archived plan excluded
        Assert.AreEqual(299m, json.GetProperty("plans")[0].GetProperty("price").GetDecimal());
        Assert.IsFalse(json.GetProperty("truncated").GetBoolean());
        Assert.IsTrue(Stub.Calls.Single().Query.Contains("per_page=200"));
    }

    // ------------------------------------------------------------------ subscribe

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndSubscriptionOnce()
    {
        var customerCreated = false;
        Stub.Reset(Maxio((method, path) => (method.Method, path) switch
        {
            ("GET", "/customers/lookup.json") => customerCreated
                ? MaxioStub.Json(HttpStatusCode.OK, MaxioStub.CustomerJson(Reference))
                : MaxioStub.Json(HttpStatusCode.NotFound, ""),
            ("POST", "/customers.json") => Created(() => customerCreated = true, MaxioStub.CustomerJson(Reference)),
            ("GET", "/customers/77/subscriptions.json") => MaxioStub.Json(HttpStatusCode.OK, "[]"),
            ("POST", "/subscriptions.json") => MaxioStub.Json(HttpStatusCode.Created, MaxioStub.Subscription(501, "eshop-pro", "active")),
            _ => null,
        }));

        var response = await Client().PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        var sub = (await ReadJson(response)).GetProperty("subscription");
        Assert.AreEqual(501, sub.GetProperty("id").GetInt32());
        Assert.AreEqual("active", sub.GetProperty("state").GetString());
        Assert.AreEqual("eshop-pro", sub.GetProperty("planHandle").GetString());
        Assert.AreEqual(299m, sub.GetProperty("price").GetDecimal());
        Assert.AreEqual(JsonValueKind.String, sub.GetProperty("nextBillingDate").ValueKind);

        Assert.AreEqual(1, Stub.Count(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(1, Stub.Count(HttpMethod.Post, "/subscriptions.json"));
        var customerBody = Stub.LastBody(HttpMethod.Post, "/customers.json")!;
        StringAssert.Contains(customerBody, "\"reference\":\"" + Reference + "\"");
        var subscriptionBody = Stub.LastBody(HttpMethod.Post, "/subscriptions.json")!;
        StringAssert.Contains(subscriptionBody, "\"product_handle\":\"eshop-pro\"");
        StringAssert.Contains(subscriptionBody, "\"customer_id\":77");
        StringAssert.Contains(subscriptionBody, "\"payment_collection_method\":\"remittance\"");
        Assert.IsFalse(subscriptionBody.Contains("defer_signup"), "defaulted members must stay off the wire");
    }

    [TestMethod]
    public async Task SubscribeRepeatReturnsTheLiveSubscriptionWithoutWriting()
    {
        Stub.Reset(Maxio((method, path) => (method.Method, path) switch
        {
            ("GET", "/customers/lookup.json") => MaxioStub.Json(HttpStatusCode.OK, MaxioStub.CustomerJson(Reference)),
            ("GET", "/customers/77/subscriptions.json") => MaxioStub.Json(HttpStatusCode.OK, MaxioStub.List(
                MaxioStub.Subscription(400, "eshop-pro", "canceled"),
                MaxioStub.Subscription(501, "eshop-pro", "active"))),
            _ => null,
        }));

        var responses = await Task.WhenAll(
            Client().PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" })),
            Client().PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" })));

        foreach (var response in responses)
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            var json = await ReadJson(response);
            Assert.AreEqual(501, json.GetProperty("subscription").GetProperty("id").GetInt32());
            Assert.IsFalse(json.GetProperty("isNew").GetBoolean());
        }
        Assert.AreEqual(0, Stub.Calls.Count(c => c.Method != HttpMethod.Get));
    }

    [TestMethod]
    public async Task SubscribeToAPlanNotOfferedIsRejectedBeforeAnyWrite()
    {
        Stub.Reset(Maxio((_, _) => null));

        var response = await Client().PostAsync("api/subscriptions", Body(new { planHandle = "old-plan" }));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual("unknown_plan", (await ReadJson(response)).GetProperty("Code").GetString());
        Assert.AreEqual(0, Stub.Calls.Count(c => c.Method != HttpMethod.Get));
    }

    [TestMethod]
    public async Task SubscribeAfterDroppedConnectionReconcilesWithoutResending()
    {
        var sent = false;
        Stub.Reset(Maxio((method, path) => (method.Method, path) switch
        {
            ("GET", "/customers/lookup.json") => MaxioStub.Json(HttpStatusCode.OK, MaxioStub.CustomerJson(Reference)),
            ("GET", "/customers/77/subscriptions.json") => MaxioStub.Json(HttpStatusCode.OK,
                sent ? MaxioStub.List(MaxioStub.Subscription(502, "eshop-pro", "active")) : "[]"),
            ("POST", "/subscriptions.json") => Throw(() => sent = true),
            _ => null,
        }));

        var response = await Client().PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        Assert.AreEqual(502, (await ReadJson(response)).GetProperty("subscription").GetProperty("id").GetInt32());
        Assert.AreEqual(1, Stub.Count(HttpMethod.Post, "/subscriptions.json"), "a write is never resent");
    }

    [TestMethod]
    public async Task SubscribeWithUnknownOutcomeIsA504NotASuccess()
    {
        Stub.Reset(Maxio((method, path) => (method.Method, path) switch
        {
            ("GET", "/customers/lookup.json") => MaxioStub.Json(HttpStatusCode.OK, MaxioStub.CustomerJson(Reference)),
            ("GET", "/customers/77/subscriptions.json") => MaxioStub.Json(HttpStatusCode.OK, "[]"),
            ("POST", "/subscriptions.json") => Throw(() => { }),
            _ => null,
        }));

        var response = await Client().PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.AreEqual("outcome_unknown", (await ReadJson(response)).GetProperty("Code").GetString());
        Assert.AreEqual(1, Stub.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task SubscribeRefusedByMaxioReturns422WithItsReason()
    {
        Stub.Reset(Maxio((method, path) => (method.Method, path) switch
        {
            ("GET", "/customers/lookup.json") => MaxioStub.Json(HttpStatusCode.OK, MaxioStub.CustomerJson(Reference)),
            ("GET", "/customers/77/subscriptions.json") => MaxioStub.Json(HttpStatusCode.OK, "[]"),
            ("POST", "/subscriptions.json") => MaxioStub.Json(HttpStatusCode.UnprocessableEntity, """{ "errors": ["Product is not available."] }"""),
            _ => null,
        }));

        var response = await Client().PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }));

        Assert.AreEqual((HttpStatusCode)422, response.StatusCode);
        Assert.AreEqual("Product is not available.", (await ReadJson(response)).GetProperty("Message").GetString());
        Assert.AreEqual(1, Stub.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task ProviderOutageOnWriteIsNotRetried()
    {
        Stub.Reset(Maxio((method, path) => (method.Method, path) switch
        {
            ("GET", "/customers/lookup.json") => MaxioStub.Json(HttpStatusCode.OK, MaxioStub.CustomerJson(Reference)),
            ("GET", "/customers/77/subscriptions.json") => MaxioStub.Json(HttpStatusCode.OK,
                MaxioStub.List(MaxioStub.Subscription(501, "eshop-pro", "active"))),
            ("DELETE", "/subscriptions/501.json") => MaxioStub.Json(HttpStatusCode.ServiceUnavailable, "{}"),
            _ => null,
        }));

        var response = await Client().PostAsync("api/subscriptions/501/cancel", null);

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.AreEqual(1, Stub.Count(HttpMethod.Delete, "/subscriptions/501.json"), "a write is never resent");
    }

    // ------------------------------------------------------------------ my subscriptions

    [TestMethod]
    public async Task MySubscriptionsIsEmptyForAUserWithoutABillingCustomer()
    {
        Stub.Reset(Maxio((method, path) => (method.Method, path) switch
        {
            ("GET", "/customers/lookup.json") => MaxioStub.Json(HttpStatusCode.NotFound, ""),
            _ => null,
        }));

        var response = await Client().GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(0, (await ReadJson(response)).GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(0, Stub.Calls.Count(c => c.Method != HttpMethod.Get), "a read never creates a customer");
    }

    // ------------------------------------------------------------------ switch

    [TestMethod]
    public async Task SwitchMovesTheSubscriptionToTheNewPlan()
    {
        Stub.Reset(Maxio((method, path) => (method.Method, path) switch
        {
            ("GET", "/customers/lookup.json") => MaxioStub.Json(HttpStatusCode.OK, MaxioStub.CustomerJson(Reference)),
            ("GET", "/customers/77/subscriptions.json") => MaxioStub.Json(HttpStatusCode.OK,
                MaxioStub.List(MaxioStub.Subscription(501, "eshop-pro", "active"))),
            ("PUT", "/subscriptions/501.json") => MaxioStub.Json(HttpStatusCode.OK, MaxioStub.Subscription(501, "basic-plan", "active", 2900)),
            _ => null,
        }));

        var response = await Client().PostAsync("api/subscriptions/501/switch", Body(new { planHandle = "basic-plan" }));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        Assert.AreEqual("basic-plan", (await ReadJson(response)).GetProperty("subscription").GetProperty("planHandle").GetString());
        StringAssert.Contains(Stub.LastBody(HttpMethod.Put, "/subscriptions/501.json")!, "\"product_handle\":\"basic-plan\"");
    }

    [TestMethod]
    public async Task SwitchToTheCurrentPlanIsAnsweredWithoutWriting()
    {
        Stub.Reset(Maxio((method, path) => (method.Method, path) switch
        {
            ("GET", "/customers/lookup.json") => MaxioStub.Json(HttpStatusCode.OK, MaxioStub.CustomerJson(Reference)),
            ("GET", "/customers/77/subscriptions.json") => MaxioStub.Json(HttpStatusCode.OK,
                MaxioStub.List(MaxioStub.Subscription(501, "basic-plan", "active", 2900))),
            _ => null,
        }));

        var response = await Client().PostAsync("api/subscriptions/501/switch", Body(new { planHandle = "basic-plan" }));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(0, Stub.Count(HttpMethod.Put, "/subscriptions/"));
    }

    [TestMethod]
    public async Task SwitchOfASubscriptionTheCallerDoesNotOwnIs404()
    {
        Stub.Reset(Maxio((method, path) => (method.Method, path) switch
        {
            ("GET", "/customers/lookup.json") => MaxioStub.Json(HttpStatusCode.OK, MaxioStub.CustomerJson(Reference)),
            ("GET", "/customers/77/subscriptions.json") => MaxioStub.Json(HttpStatusCode.OK,
                MaxioStub.List(MaxioStub.Subscription(501, "eshop-pro", "active"))),
            _ => null,
        }));

        var response = await Client().PostAsync("api/subscriptions/999/switch", Body(new { planHandle = "basic-plan" }));

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.AreEqual(0, Stub.Calls.Count(c => c.Method != HttpMethod.Get));
    }

    // ------------------------------------------------------------------ cancel

    [TestMethod]
    public async Task CancelEndsTheSubscription()
    {
        Stub.Reset(Maxio((method, path) => (method.Method, path) switch
        {
            ("GET", "/customers/lookup.json") => MaxioStub.Json(HttpStatusCode.OK, MaxioStub.CustomerJson(Reference)),
            ("GET", "/customers/77/subscriptions.json") => MaxioStub.Json(HttpStatusCode.OK,
                MaxioStub.List(MaxioStub.Subscription(501, "eshop-pro", "active"))),
            ("DELETE", "/subscriptions/501.json") => MaxioStub.Json(HttpStatusCode.OK, MaxioStub.Subscription(501, "eshop-pro", "canceled")),
            _ => null,
        }));

        var response = await Client().PostAsync("api/subscriptions/501/cancel", null);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var sub = (await ReadJson(response)).GetProperty("subscription");
        Assert.AreEqual("canceled", sub.GetProperty("state").GetString());
        Assert.IsFalse(sub.GetProperty("isActive").GetBoolean());
        Assert.AreEqual(JsonValueKind.Null, sub.GetProperty("nextBillingDate").ValueKind);
    }

    [TestMethod]
    public async Task CancelRefusedAsAlreadyCanceledIsSettledByARead()
    {
        Stub.Reset(Maxio((method, path) => (method.Method, path) switch
        {
            ("GET", "/customers/lookup.json") => MaxioStub.Json(HttpStatusCode.OK, MaxioStub.CustomerJson(Reference)),
            ("GET", "/customers/77/subscriptions.json") => MaxioStub.Json(HttpStatusCode.OK,
                MaxioStub.List(MaxioStub.Subscription(501, "eshop-pro", "active"))),
            ("DELETE", "/subscriptions/501.json") => MaxioStub.Json(HttpStatusCode.UnprocessableEntity,
                """{ "errors": ["The subscription is already canceled"] }"""),
            ("GET", "/subscriptions/501.json") => MaxioStub.Json(HttpStatusCode.OK, MaxioStub.Subscription(501, "eshop-pro", "canceled")),
            _ => null,
        }));

        var response = await Client().PostAsync("api/subscriptions/501/cancel", null);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        Assert.AreEqual("canceled", (await ReadJson(response)).GetProperty("subscription").GetProperty("state").GetString());
        Assert.AreEqual(1, Stub.Count(HttpMethod.Delete, "/subscriptions/501.json"));
    }

    // ------------------------------------------------------------------ helpers

    private static HttpResponseMessage Created(Action sideEffect, string json)
    {
        sideEffect();
        return MaxioStub.Json(HttpStatusCode.Created, json);
    }

    private static HttpResponseMessage Throw(Action sideEffect)
    {
        sideEffect();
        throw new HttpRequestException("connection reset by stub");
    }
}
