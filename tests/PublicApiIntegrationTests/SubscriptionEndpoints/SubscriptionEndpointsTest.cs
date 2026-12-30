using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Drives the subscription endpoints end to end (endpoint → billing service → Maxio SDK) against
/// <see cref="FakeMaxio"/>. No network, no credentials: appsettings.test.json supplies placeholder Maxio settings.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private FakeMaxio _maxio = null!;
    private WebApplicationFactory<Program> _factory = null!;

    [TestInitialize]
    public void Init()
    {
        _maxio = new FakeMaxio();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => _maxio)));
    }

    [TestCleanup]
    public void Cleanup() => _factory.Dispose();

    private HttpClient Client(string? token = null)
    {
        var client = _factory.CreateClient();
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    private static StringContent Plan(string handle) =>
        new(JsonSerializer.Serialize(new { planHandle = handle }), Encoding.UTF8, "application/json");

    private static async Task<int> SubscriptionId(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("subscription").GetProperty("id").GetInt32();

    private static async Task<JsonElement> Body(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task EndpointsRequireAToken()
    {
        var client = Client();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions", Plan("eshop-pro"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions/1/switch", Plan("basic-plan"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions/1/cancel", null)).StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsPlansOfTheConfiguredFamily()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var body = await Body(response);
        var handles = body.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToList();
        CollectionAssert.AreEquivalent(new[] { "eshop-pro", "basic-plan" }, handles);
        Assert.IsTrue(body.GetProperty("isComplete").GetBoolean());
        Assert.AreEqual(299m, body.GetProperty("plans")[0].GetProperty("price").GetDecimal());
    }

    [TestMethod]
    public async Task DoubleSubscribeCreatesOneCustomerAndOneSubscription()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());

        var responses = await Task.WhenAll(
            client.PostAsync("api/subscriptions", Plan("eshop-pro")),
            client.PostAsync("api/subscriptions", Plan("eshop-pro")));
        var third = await client.PostAsync("api/subscriptions", Plan("eshop-pro"));

        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, responses.Select(r => r.StatusCode).ToArray());
        Assert.AreEqual(HttpStatusCode.OK, third.StatusCode);
        var ids = new[] { await SubscriptionId(responses[0]), await SubscriptionId(responses[1]), await SubscriptionId(third) };
        Assert.AreEqual(1, ids.Distinct().Count());
        Assert.AreEqual(1, _maxio.Count("POST /customers.json"));
        Assert.AreEqual(1, _maxio.Count("POST /subscriptions.json"));

        var sub = _maxio.Subscriptions.Values.Single();
        Assert.AreEqual("eshop-pro", sub.Plan.Handle);
        Assert.AreEqual("remittance", sub.CollectionMethod, "no card is collected, so collection must not be automatic");

        var created = await Body(responses.Single(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual("active", created.GetProperty("subscription").GetProperty("state").GetString());
        Assert.AreEqual(299m, created.GetProperty("subscription").GetProperty("price").GetDecimal());
        Assert.AreEqual(JsonValueKind.String, created.GetProperty("subscription").GetProperty("nextBillingAt").ValueKind);
        Assert.IsTrue(created.GetProperty("created").GetBoolean());
    }

    [TestMethod]
    public async Task StatementBasedSiteSubscribesWithInvoiceCollection()
    {
        _maxio.RelationshipInvoicing = false;
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Plan("basic-plan"));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual("invoice", _maxio.Subscriptions.Values.Single().CollectionMethod);
    }

    [TestMethod]
    public async Task RejectsPlansTheShopDoesNotOffer()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());

        var unknown = await client.PostAsync("api/subscriptions", Plan("api-call"));
        var missing = await client.PostAsync("api/subscriptions", new StringContent("{}", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.AreEqual(0, _maxio.Count("POST /subscriptions.json"));
    }

    [TestMethod]
    public async Task SwitchMovesTheSubscriptionAndARepeatIsAnsweredWithoutAnotherMigration()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var id = await SubscriptionId(await client.PostAsync("api/subscriptions", Plan("eshop-pro")));

        var switched = await client.PostAsync($"api/subscriptions/{id}/switch", Plan("basic-plan"));
        var repeat = await client.PostAsync($"api/subscriptions/{id}/switch", Plan("basic-plan"));

        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
        Assert.AreEqual("basic-plan", (await Body(switched)).GetProperty("subscription").GetProperty("planHandle").GetString());
        Assert.AreEqual("basic-plan", _maxio.Subscriptions[id].Plan.Handle);
        Assert.AreEqual(1, _maxio.Count($"POST /subscriptions/{id}/migrations.json"));
        StringAssert.Contains(_maxio.Bodies[_maxio.Requests.IndexOf($"POST /subscriptions/{id}/migrations.json")], "\"preserve_period\":true");

        var unknown = await client.PostAsync($"api/subscriptions/{id}/switch", Plan("no-such-plan"));
        Assert.AreEqual(HttpStatusCode.BadRequest, unknown.StatusCode);
    }

    [TestMethod]
    public async Task CancelEndsTheSubscriptionOnceAndAllowsANewSubscribe()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var id = await SubscriptionId(await client.PostAsync("api/subscriptions", Plan("eshop-pro")));

        var cancels = await Task.WhenAll(
            client.PostAsync($"api/subscriptions/{id}/cancel", null),
            client.PostAsync($"api/subscriptions/{id}/cancel", null));

        Assert.IsTrue(cancels.All(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual("canceled", (await Body(cancels[0])).GetProperty("subscription").GetProperty("state").GetString());
        Assert.AreEqual(1, _maxio.Count($"DELETE /subscriptions/{id}.json"));

        var switchCanceled = await client.PostAsync($"api/subscriptions/{id}/switch", Plan("basic-plan"));
        Assert.AreEqual(HttpStatusCode.Conflict, switchCanceled.StatusCode);

        var again = await client.PostAsync("api/subscriptions", Plan("eshop-pro"));
        Assert.AreEqual(HttpStatusCode.Created, again.StatusCode);
        Assert.AreNotEqual(id, await SubscriptionId(again));

        var mine = await Body(await client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(2, mine.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(1, mine.GetProperty("subscriptions").EnumerateArray().Count(s => s.GetProperty("isActive").GetBoolean()));
    }

    [TestMethod]
    public async Task AShopperCannotTouchAnotherShoppersSubscription()
    {
        var id = await SubscriptionId(await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Plan("eshop-pro")));
        var other = Client(ApiTokenHelper.GetAdminUserToken());

        Assert.AreEqual(HttpStatusCode.NotFound, (await other.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.PostAsync($"api/subscriptions/{id}/switch", Plan("basic-plan"))).StatusCode);
        Assert.AreEqual(0, _maxio.Count($"DELETE /subscriptions/{id}.json"));
        Assert.AreEqual(0, (await Body(await other.GetAsync("api/my-subscriptions"))).GetProperty("subscriptions").GetArrayLength());
    }

    [TestMethod]
    public async Task AMaxioRefusalIsReturnedWithItsReasons()
    {
        _maxio.Override = r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/subscriptions.json"
            ? FakeMaxio.Json((HttpStatusCode)422, new JsonObject { ["errors"] = new JsonArray("No payment method was on file for the $299.00 balance") })
            : null;

        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Plan("eshop-pro"));

        Assert.AreEqual((HttpStatusCode)422, response.StatusCode);
        var body = await Body(response);
        Assert.AreEqual("No payment method was on file for the $299.00 balance", body.GetProperty("errors")[0].GetString());
    }

    [TestMethod]
    public async Task AWriteIsSentOnceEvenWhenMaxioAnswers503()
    {
        _maxio.Override = r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/subscriptions.json"
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("") }
            : null;

        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Plan("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.AreEqual(1, _maxio.Count("POST /subscriptions.json"), "the SDK must not resend a write");
    }

    [TestMethod]
    public async Task ADroppedConnectionAfterMaxioActedIsSettledByReadingBack()
    {
        _maxio.DropAfterApplying = r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/subscriptions.json";

        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Plan("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, _maxio.Count("POST /subscriptions.json"));
        Assert.AreEqual(_maxio.Subscriptions.Keys.Single(), await SubscriptionId(response));
    }

    [TestMethod]
    public async Task ADroppedConnectionWithNoTraceAtMaxioIsReportedAsUnknownOutcome()
    {
        _maxio.Override = r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/subscriptions.json"
            ? throw new HttpRequestException("connection reset (simulated)")
            : null;

        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Plan("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.AreEqual(1, _maxio.Count("POST /subscriptions.json"));
    }
}
