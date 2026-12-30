using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>PublicApi with the Maxio SDK's HttpClient routed to a <see cref="FakeMaxio"/>.</summary>
public sealed class FakeMaxioApplication : WebApplicationFactory<Program>
{
    public FakeMaxio Maxio { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureTestServices(services =>
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => Maxio));
    }
}

[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private FakeMaxioApplication _app = null!;

    [TestInitialize]
    public void Init() => _app = new FakeMaxioApplication();

    [TestCleanup]
    public void Cleanup() => _app.Dispose();

    private HttpClient Client(string? token = null)
    {
        var client = _app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token ?? ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string plan) =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle = plan });

    private static async Task<JsonElement> Body(HttpResponseMessage response) =>
        JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync(), Json);

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("POST", "api/subscriptions/1/switch")]
    [DataRow("POST", "api/subscriptions/1/cancel")]
    public async Task RequiresAJwt(string method, string url)
    {
        var client = _app.CreateClient();
        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), url)
        {
            Content = JsonContent.Create(new { planHandle = "eshop-pro" }),
        });

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, _app.Maxio.Count(".*"));
    }

    [TestMethod]
    public async Task ListsThePlansOfTheConfiguredFamily()
    {
        var response = await Client().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var plans = (await Body(response)).GetProperty("plans").EnumerateArray().ToList();
        CollectionAssert.AreEquivalent(new[] { "eshop-pro", "basic-plan" }, plans.Select(p => p.GetProperty("handle").GetString()).ToArray());
        Assert.AreEqual(299m, plans.Single(p => p.GetProperty("handle").GetString() == "eshop-pro").GetProperty("price").GetDecimal());
        Assert.AreEqual(1, _app.Maxio.Count("GET /product_families/handle(%3A|:)test-family/products.json"));
    }

    [TestMethod]
    public async Task SubscribeCreatesOneCustomerAndOneSubscriptionEvenWhenDoubleClicked()
    {
        var client = Client();

        var answers = await Task.WhenAll(Subscribe(client, "eshop-pro"), Subscribe(client, "eshop-pro"));
        var third = await Subscribe(client, "eshop-pro");

        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, answers.Select(a => a.StatusCode).ToArray());
        Assert.AreEqual(HttpStatusCode.OK, third.StatusCode);
        var ids = new[] { answers[0], answers[1], third }
            .Select(r => Body(r).Result.GetProperty("subscription").GetProperty("id").GetInt32())
            .Distinct().ToList();
        Assert.AreEqual(1, ids.Count);
        Assert.AreEqual(1, _app.Maxio.CustomerCount());
        Assert.AreEqual(1, _app.Maxio.SubscriptionCount());
        Assert.AreEqual(1, _app.Maxio.Count("POST /subscriptions.json"));

        var created = await Body(answers.Single(a => a.StatusCode == HttpStatusCode.Created));
        var subscription = created.GetProperty("subscription");
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual("eshop-pro", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual(29900, subscription.GetProperty("priceInCents").GetInt64());
        Assert.AreNotEqual(JsonValueKind.Null, subscription.GetProperty("nextBillingAt").ValueKind);

        // The new subscription is invoice-collected (no card in this flow) and the customer carries a stable reference.
        StringAssert.Contains(_app.Maxio.LastBodies["POST /subscriptions.json"], "\"payment_collection_method\":\"remittance\"");
        StringAssert.Contains(_app.Maxio.LastBodies["POST /customers.json"], "\"reference\":\"eshop-user-");
    }

    [TestMethod]
    public async Task SubscribeToAnUnofferedPlanIsRejectedWithoutWriting()
    {
        var response = await Subscribe(Client(), "not-a-plan");

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual("plan_not_found", (await Body(response)).GetProperty("code").GetString());
        Assert.AreEqual(0, _app.Maxio.Count("POST .*"));
    }

    [TestMethod]
    public async Task SubscribeWithoutAPlanHandleIsA400()
    {
        var response = await Client().PostAsJsonAsync("api/subscriptions", new { });

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, _app.Maxio.Count(".*"));
    }

    [TestMethod]
    public async Task ALostSubscribeResponseIsReconciledByReadingBack()
    {
        _app.Maxio.DropResponseAfterActing = r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/subscriptions.json";

        var response = await Subscribe(Client(), "eshop-pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, _app.Maxio.Count("POST /subscriptions.json"), "a write is never resent");
        Assert.AreEqual(1, _app.Maxio.SubscriptionCount());
    }

    [TestMethod]
    public async Task ASubscribeThatNeverLandedIsReportedAsUnknownNotSuccess()
    {
        _app.Maxio.Before = r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/subscriptions.json"
            ? throw new HttpRequestException("connection reset")
            : null;

        var response = await Subscribe(Client(), "eshop-pro");

        Assert.AreEqual(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.AreEqual("outcome_unknown", (await Body(response)).GetProperty("code").GetString());
        Assert.AreEqual(1, _app.Maxio.Count("POST /subscriptions.json"), "a write is never resent");
    }

    [TestMethod]
    public async Task AProvider503OnAWriteIsNotRetried()
    {
        _app.Maxio.Before = r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/subscriptions.json"
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : null;

        var response = await Subscribe(Client(), "eshop-pro");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.AreEqual(1, _app.Maxio.Count("POST /subscriptions.json"));
    }

    [TestMethod]
    public async Task MySubscriptionsIsEmptyForANewShopperAndCreatesNoCustomer()
    {
        var response = await Client().GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(0, (await Body(response)).GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(0, _app.Maxio.CustomerCount());
    }

    [TestMethod]
    public async Task SwitchMovesTheSubscriptionToTheNewPlanOnce()
    {
        var client = Client();
        var id = (await Body(await Subscribe(client, "eshop-pro"))).GetProperty("subscription").GetProperty("id").GetInt32();

        var first = await client.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = "basic-plan" });
        var again = await client.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = "basic-plan" });

        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        var switched = await Body(first);
        Assert.IsTrue(switched.GetProperty("changed").GetBoolean());
        Assert.AreEqual("basic-plan", switched.GetProperty("subscription").GetProperty("planHandle").GetString());
        Assert.IsFalse((await Body(again)).GetProperty("changed").GetBoolean());
        Assert.AreEqual(1, _app.Maxio.Count($"PUT /subscriptions/{id}.json"));
        StringAssert.Contains(_app.Maxio.LastBodies[$"PUT /subscriptions/{id}.json"], "\"product_change_delayed\":false");

        var mine = await Body(await client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual("basic-plan", mine.GetProperty("subscriptions")[0].GetProperty("planHandle").GetString());
    }

    [TestMethod]
    public async Task CancelEndsTheSubscriptionOnce()
    {
        var client = Client();
        var id = (await Body(await Subscribe(client, "eshop-pro"))).GetProperty("subscription").GetProperty("id").GetInt32();

        var answers = await Task.WhenAll(client.PostAsync($"api/subscriptions/{id}/cancel", null), client.PostAsync($"api/subscriptions/{id}/cancel", null));
        var again = await client.PostAsync($"api/subscriptions/{id}/cancel", null);

        Assert.IsTrue(answers.All(a => a.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        var canceled = (await Body(again)).GetProperty("subscription");
        Assert.AreEqual("canceled", canceled.GetProperty("state").GetString());
        Assert.IsFalse(canceled.GetProperty("isActive").GetBoolean());
        Assert.AreEqual(1, _app.Maxio.Count($"DELETE /subscriptions/{id}.json"));

        // Switching an ended subscription is refused; subscribing again is a new subscription.
        var switchAfter = await client.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = "basic-plan" });
        Assert.AreEqual(HttpStatusCode.Conflict, switchAfter.StatusCode);
        var resubscribe = await Subscribe(client, "eshop-pro");
        Assert.AreEqual(HttpStatusCode.Created, resubscribe.StatusCode);
        Assert.AreEqual(2, _app.Maxio.SubscriptionCount());
    }

    [TestMethod]
    public async Task AShopperCannotTouchAnotherShoppersSubscription()
    {
        var owner = Client(ApiTokenHelper.GetNormalUserToken());
        var id = (await Body(await Subscribe(owner, "eshop-pro"))).GetProperty("subscription").GetProperty("id").GetInt32();
        var other = Client(ApiTokenHelper.GetAdminUserToken());

        var cancel = await other.PostAsync($"api/subscriptions/{id}/cancel", null);
        var switchPlan = await other.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = "basic-plan" });

        Assert.AreEqual(HttpStatusCode.NotFound, cancel.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, switchPlan.StatusCode);
        Assert.AreEqual(0, _app.Maxio.Count("DELETE .*"));
        Assert.AreEqual(0, _app.Maxio.Count("PUT .*"));
    }
}
