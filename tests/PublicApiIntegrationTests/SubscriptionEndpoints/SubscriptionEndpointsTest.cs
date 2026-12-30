using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private const string Products = """
        [
          {"product":{"id":1,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"}},
          {"product":{"id":2,"handle":"basic-plan","name":"Basic Plan","price_in_cents":2900,"interval":1,"interval_unit":"month"}},
          {"product":{"id":3,"handle":"old-plan","name":"Old","price_in_cents":100,"interval":1,"interval_unit":"month","archived_at":"2024-01-01T00:00:00Z"}}
        ]
        """;

    private const string Customer = """{"customer":{"id":77,"reference":"demouser@microsoft.com","email":"demouser@microsoft.com"}}""";
    private const string Site = """{"site":{"id":1,"subdomain":"test-site","relationship_invoicing_enabled":true}}""";

    private static string Sub(int id, string handle, string state) =>
        "{\"subscription\":{\"id\":" + id + ",\"state\":\"" + state + "\",\"product_price_in_cents\":2900," +
        "\"created_at\":\"2026-01-01T00:00:00Z\",\"next_assessment_at\":\"2026-02-01T00:00:00Z\"," +
        "\"product\":{\"id\":1,\"handle\":\"" + handle + "\",\"name\":\"" + handle + "\",\"price_in_cents\":2900}}}";

    private static HttpClient ClientFor(StubbedMaxioApplication app, bool authenticated = true)
    {
        var client = app.CreateClient();
        if (authenticated)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        }
        return client;
    }

    private static StringContent Body(object value) =>
        new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadJson(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task EndpointsRequireAToken()
    {
        using var app = new StubbedMaxioApplication();
        var client = ClientFor(app, authenticated: false);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }))).StatusCode);
        Assert.AreEqual(0, app.Stub.Requests.Count);
    }

    [TestMethod]
    public async Task ListsNonArchivedPlansOfTheConfiguredFamily()
    {
        using var app = new StubbedMaxioApplication();
        app.Stub.Responder = (req, _) => MaxioStub.Json(HttpStatusCode.OK, Products);

        var response = await ClientFor(app).GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var json = await ReadJson(response);
        Assert.AreEqual(2, json.GetProperty("plans").GetArrayLength());
        Assert.AreEqual(299m, json.GetProperty("plans")[0].GetProperty("price").GetDecimal());
        Assert.IsTrue(json.GetProperty("isComplete").GetBoolean());
        Assert.AreEqual(1, app.Stub.Count(HttpMethod.Get, "/product_families/handle:test-family/products.json"));
    }

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndSubscriptionOnce()
    {
        using var app = new StubbedMaxioApplication();
        var customerCreated = false;
        app.Stub.Responder = (req, _) => (req.Method.Method, req.RequestUri!.AbsolutePath) switch
        {
            ("GET", var p) when p.EndsWith("/products.json") => MaxioStub.Json(HttpStatusCode.OK, Products),
            ("GET", "/customers/lookup.json") => customerCreated ? MaxioStub.Json(HttpStatusCode.OK, Customer) : MaxioStub.Json(HttpStatusCode.NotFound, "{}"),
            ("POST", "/customers.json") => Created(ref customerCreated),
            ("GET", "/customers/77/subscriptions.json") => MaxioStub.Json(HttpStatusCode.OK, "[]"),
            ("GET", "/site.json") => MaxioStub.Json(HttpStatusCode.OK, Site),
            ("POST", "/subscriptions.json") => MaxioStub.Json(HttpStatusCode.Created, Sub(501, "eshop-pro", "active")),
            _ => MaxioStub.Json(HttpStatusCode.NotFound, "{}"),
        };

        var response = await ClientFor(app).PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var json = await ReadJson(response);
        Assert.AreEqual(501, json.GetProperty("subscription").GetProperty("id").GetInt32());
        Assert.AreEqual("active", json.GetProperty("subscription").GetProperty("state").GetString());
        Assert.IsFalse(json.GetProperty("alreadyInRequestedState").GetBoolean());
        Assert.AreEqual(1, app.Stub.Count(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(1, app.Stub.Count(HttpMethod.Post, "/subscriptions.json"));
        var createBody = app.Stub.LastBody(HttpMethod.Post, "/subscriptions.json")!;
        StringAssert.Contains(createBody, "\"product_handle\":\"eshop-pro\"");
        StringAssert.Contains(createBody, "\"customer_id\":77");
        StringAssert.Contains(createBody, "\"payment_collection_method\":\"remittance\"");
        StringAssert.Contains(app.Stub.LastBody(HttpMethod.Post, "/customers.json")!, "\"reference\":\"demouser@microsoft.com\"");

        static HttpResponseMessage Created(ref bool flag)
        {
            flag = true;
            return MaxioStub.Json(HttpStatusCode.Created, Customer);
        }
    }

    [TestMethod]
    public async Task SubscribeIsARepeatWhenALiveSubscriptionToThePlanExists()
    {
        using var app = new StubbedMaxioApplication();
        app.Stub.Responder = (req, _) => (req.Method.Method, req.RequestUri!.AbsolutePath) switch
        {
            ("GET", var p) when p.EndsWith("/products.json") => MaxioStub.Json(HttpStatusCode.OK, Products),
            ("GET", "/customers/lookup.json") => MaxioStub.Json(HttpStatusCode.OK, Customer),
            ("GET", "/customers/77/subscriptions.json") => MaxioStub.Json(HttpStatusCode.OK, $"[{Sub(9, "eshop-pro", "active")}]"),
            ("GET", "/site.json") => MaxioStub.Json(HttpStatusCode.OK, Site),
            _ => MaxioStub.Json(HttpStatusCode.InternalServerError, "{}"),
        };

        var client = ClientFor(app);
        var first = client.PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }));
        var second = client.PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }));
        var responses = await Task.WhenAll(first, second);

        foreach (var response in responses)
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            var json = await ReadJson(response);
            Assert.AreEqual(9, json.GetProperty("subscription").GetProperty("id").GetInt32());
            Assert.IsTrue(json.GetProperty("alreadyInRequestedState").GetBoolean());
        }
        Assert.AreEqual(0, app.Stub.Count(HttpMethod.Post, "/subscriptions.json"));
        Assert.AreEqual(0, app.Stub.Count(HttpMethod.Post, "/customers.json"));
    }

    [TestMethod]
    public async Task SubscribeToAnUnknownPlanIsRejectedWithoutWrites()
    {
        using var app = new StubbedMaxioApplication();
        app.Stub.Responder = (req, _) => MaxioStub.Json(HttpStatusCode.OK, Products);

        var response = await ClientFor(app).PostAsync("api/subscriptions", Body(new { planHandle = "old-plan" }));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.IsTrue(app.Stub.Requests.TrueForAll(r => r.Method == HttpMethod.Get));
    }

    [TestMethod]
    public async Task SubscribeWriteIsSentOnceAndAProvider5xxStands()
    {
        using var app = new StubbedMaxioApplication();
        app.Stub.Responder = (req, _) => (req.Method.Method, req.RequestUri!.AbsolutePath) switch
        {
            ("GET", var p) when p.EndsWith("/products.json") => MaxioStub.Json(HttpStatusCode.OK, Products),
            ("GET", "/customers/lookup.json") => MaxioStub.Json(HttpStatusCode.OK, Customer),
            ("GET", "/customers/77/subscriptions.json") => MaxioStub.Json(HttpStatusCode.OK, "[]"),
            ("GET", "/site.json") => MaxioStub.Json(HttpStatusCode.OK, Site),
            ("POST", "/subscriptions.json") => MaxioStub.Json(HttpStatusCode.ServiceUnavailable, "{}"),
            _ => MaxioStub.Json(HttpStatusCode.NotFound, "{}"),
        };

        var response = await ClientFor(app).PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.AreEqual(1, app.Stub.Count(HttpMethod.Post, "/subscriptions.json"), "the SDK must not resend a write");
    }

    [TestMethod]
    public async Task SubscribeAfterADroppedConnectionIsSettledByTheRead()
    {
        using var app = new StubbedMaxioApplication();
        var sent = false;
        app.Stub.Responder = (req, _) => (req.Method.Method, req.RequestUri!.AbsolutePath) switch
        {
            ("GET", var p) when p.EndsWith("/products.json") => MaxioStub.Json(HttpStatusCode.OK, Products),
            ("GET", "/customers/lookup.json") => MaxioStub.Json(HttpStatusCode.OK, Customer),
            ("GET", "/customers/77/subscriptions.json") => MaxioStub.Json(HttpStatusCode.OK, sent ? $"[{Sub(42, "eshop-pro", "active")}]" : "[]"),
            ("GET", "/site.json") => MaxioStub.Json(HttpStatusCode.OK, Site),
            ("POST", "/subscriptions.json") => Drop(ref sent),
            _ => MaxioStub.Json(HttpStatusCode.NotFound, "{}"),
        };

        var response = await ClientFor(app).PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(42, (await ReadJson(response)).GetProperty("subscription").GetProperty("id").GetInt32());
        Assert.AreEqual(1, app.Stub.Count(HttpMethod.Post, "/subscriptions.json"));

        static HttpResponseMessage Drop(ref bool flag)
        {
            flag = true; // Maxio acted, then the connection dropped before we read the answer.
            throw new HttpRequestException("connection reset");
        }
    }

    [TestMethod]
    public async Task SubscribeWithAnUnconfirmedOutcomeIsA504()
    {
        using var app = new StubbedMaxioApplication();
        app.Stub.Responder = (req, _) => (req.Method.Method, req.RequestUri!.AbsolutePath) switch
        {
            ("GET", var p) when p.EndsWith("/products.json") => MaxioStub.Json(HttpStatusCode.OK, Products),
            ("GET", "/customers/lookup.json") => MaxioStub.Json(HttpStatusCode.OK, Customer),
            ("GET", "/customers/77/subscriptions.json") => MaxioStub.Json(HttpStatusCode.OK, "[]"),
            ("GET", "/site.json") => MaxioStub.Json(HttpStatusCode.OK, Site),
            ("POST", "/subscriptions.json") => throw new HttpRequestException("connection reset"),
            _ => MaxioStub.Json(HttpStatusCode.NotFound, "{}"),
        };

        var response = await ClientFor(app).PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.AreEqual(1, app.Stub.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task SwitchSendsOneImmediateProductChange()
    {
        using var app = new StubbedMaxioApplication();
        app.Stub.Responder = (req, _) => (req.Method.Method, req.RequestUri!.AbsolutePath) switch
        {
            ("GET", var p) when p.EndsWith("/products.json") => MaxioStub.Json(HttpStatusCode.OK, Products),
            ("GET", "/customers/lookup.json") => MaxioStub.Json(HttpStatusCode.OK, Customer),
            ("GET", "/customers/77/subscriptions.json") => MaxioStub.Json(HttpStatusCode.OK, $"[{Sub(9, "eshop-pro", "active")}]"),
            ("PUT", "/subscriptions/9.json") => MaxioStub.Json(HttpStatusCode.OK, Sub(9, "basic-plan", "active")),
            _ => MaxioStub.Json(HttpStatusCode.NotFound, "{}"),
        };

        var response = await ClientFor(app).PostAsync("api/subscriptions/9/switch", Body(new { planHandle = "basic-plan" }));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("basic-plan", (await ReadJson(response)).GetProperty("subscription").GetProperty("planHandle").GetString());
        Assert.AreEqual(1, app.Stub.Count(HttpMethod.Put, "/subscriptions/9.json"));
        var body = app.Stub.LastBody(HttpMethod.Put, "/subscriptions/9.json")!;
        StringAssert.Contains(body, "\"product_handle\":\"basic-plan\"");
        Assert.IsFalse(body.Contains("product_change_delayed"), body);
        Assert.IsFalse(body.Contains("defer_signup"), body);
    }

    [TestMethod]
    public async Task SwitchOrCancelOfAnotherUsersSubscriptionIs404WithoutWrites()
    {
        using var app = new StubbedMaxioApplication();
        app.Stub.Responder = (req, _) => (req.Method.Method, req.RequestUri!.AbsolutePath) switch
        {
            ("GET", var p) when p.EndsWith("/products.json") => MaxioStub.Json(HttpStatusCode.OK, Products),
            ("GET", "/customers/lookup.json") => MaxioStub.Json(HttpStatusCode.OK, Customer),
            ("GET", "/customers/77/subscriptions.json") => MaxioStub.Json(HttpStatusCode.OK, $"[{Sub(9, "eshop-pro", "active")}]"),
            _ => MaxioStub.Json(HttpStatusCode.OK, Sub(1234, "basic-plan", "canceled")),
        };

        var client = ClientFor(app);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.PostAsync("api/subscriptions/1234/switch", Body(new { planHandle = "basic-plan" }))).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.PostAsync("api/subscriptions/1234/cancel", null)).StatusCode);
        Assert.IsTrue(app.Stub.Requests.TrueForAll(r => r.Method == HttpMethod.Get));
    }

    [TestMethod]
    public async Task CancelIsSentOnceAndRepeatsAnswerWithTheCanceledRecord()
    {
        using var app = new StubbedMaxioApplication();
        var canceled = false;
        app.Stub.Responder = (req, _) => (req.Method.Method, req.RequestUri!.AbsolutePath) switch
        {
            ("GET", "/customers/lookup.json") => MaxioStub.Json(HttpStatusCode.OK, Customer),
            ("GET", "/customers/77/subscriptions.json") => MaxioStub.Json(HttpStatusCode.OK, $"[{Sub(9, "eshop-pro", canceled ? "canceled" : "active")}]"),
            ("DELETE", "/subscriptions/9.json") => Cancel(ref canceled),
            _ => MaxioStub.Json(HttpStatusCode.NotFound, "{}"),
        };

        var client = ClientFor(app);
        var first = await client.PostAsync("api/subscriptions/9/cancel", null);
        var second = await client.PostAsync("api/subscriptions/9/cancel", null);

        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        Assert.IsFalse((await ReadJson(first)).GetProperty("alreadyInRequestedState").GetBoolean());
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var json = await ReadJson(second);
        Assert.IsTrue(json.GetProperty("alreadyInRequestedState").GetBoolean());
        Assert.IsFalse(json.GetProperty("subscription").GetProperty("isActive").GetBoolean());
        Assert.AreEqual(1, app.Stub.Count(HttpMethod.Delete, "/subscriptions/9.json"));
        var cancelBody = app.Stub.LastBody(HttpMethod.Delete, "/subscriptions/9.json") ?? string.Empty;
        Assert.IsFalse(cancelBody.Contains("cancel_at_end_of_period") || cancelBody.Contains("scheduled_cancellation_at"),
            "an immediate cancel sends no schedule options: " + cancelBody);

        static HttpResponseMessage Cancel(ref bool flag)
        {
            flag = true;
            return MaxioStub.Json(HttpStatusCode.OK, Sub(9, "eshop-pro", "canceled"));
        }
    }

    [TestMethod]
    public async Task MySubscriptionsIsEmptyAndCreatesNothingForANewShopper()
    {
        using var app = new StubbedMaxioApplication();
        app.Stub.Responder = (req, _) => MaxioStub.Json(HttpStatusCode.NotFound, "{}");

        var response = await ClientFor(app).GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(0, (await ReadJson(response)).GetProperty("subscriptions").GetArrayLength());
        Assert.IsTrue(app.Stub.Requests.TrueForAll(r => r.Method == HttpMethod.Get));
    }
}
