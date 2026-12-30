using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static SubscriptionApiFactory _factory = null!;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private FakeMaxio Maxio => _factory.Maxio;

    [ClassInitialize]
    public static void ClassInitialize(TestContext _) => _factory = new SubscriptionApiFactory();

    [ClassCleanup]
    public static void ClassCleanup() => _factory.Dispose();

    [TestInitialize]
    public void Reset() => Maxio.Reset();

    private static HttpClient Client(string? token)
    {
        var client = _factory.CreateClient();
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return client;
    }

    private static HttpClient Shopper => Client(ApiTokenHelper.GetNormalUserToken());

    private static async Task<JsonElement> Body(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string plan) =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle = plan });

    [TestMethod]
    public async Task EndpointsRequireABearerToken()
    {
        var anonymous = Client(null);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(anonymous, "eshop-pro")).StatusCode);
        Assert.AreEqual(0, Maxio.Count("GET", "/") + Maxio.Count("POST", "/"));
    }

    [TestMethod]
    public async Task PlansAreTheFamilysNonArchivedProducts()
    {
        var response = await Shopper.GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();
        var body = await Body(response);

        var handles = body.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToList();
        CollectionAssert.AreEquivalent(new[] { "eshop-pro", "basic-plan" }, handles);
        Assert.IsFalse(body.GetProperty("truncated").GetBoolean());
        var pro = body.GetProperty("plans").EnumerateArray().Single(p => p.GetProperty("handle").GetString() == "eshop-pro");
        Assert.AreEqual(299m, pro.GetProperty("price").GetDecimal());
        Assert.AreEqual("month", pro.GetProperty("intervalUnit").GetString());
    }

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndActiveSubscriptionInvoicedWithoutACard()
    {
        var response = await Subscribe(Shopper, "eshop-pro");
        response.EnsureSuccessStatusCode();
        var sub = (await Body(response)).GetProperty("subscription");

        Assert.AreEqual("eshop-pro", sub.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", sub.GetProperty("state").GetString());
        Assert.IsTrue(sub.GetProperty("isActive").GetBoolean());
        Assert.AreEqual(299m, sub.GetProperty("price").GetDecimal());
        Assert.AreEqual(new DateTimeOffset(2027, 1, 30, 0, 0, 0, TimeSpan.Zero), sub.GetProperty("nextBillingAt").GetDateTimeOffset());
        Assert.AreEqual(1, Maxio.CustomerCount);
        Assert.AreEqual("remittance", (string?)Maxio.SentSubscriptionBody!["payment_collection_method"]);
        Assert.AreEqual("eshop-pro", (string?)Maxio.SentSubscriptionBody!["product_handle"]);
    }

    [TestMethod]
    public async Task SubscribeUsesInvoiceCollectionOnStatementBasedSites()
    {
        // The site's architecture is read once per process; a fresh host sees this setting.
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.RelationshipInvoicing = false;
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        (await Subscribe(client, "basic-plan")).EnsureSuccessStatusCode();

        Assert.AreEqual("invoice", (string?)factory.Maxio.SentSubscriptionBody!["payment_collection_method"]);
    }

    [TestMethod]
    public async Task ConcurrentAndRepeatedSubscribesCreateOneCustomerAndOneSubscription()
    {
        Maxio.CreateSubscriptionDelay = TimeSpan.FromMilliseconds(300);

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Subscribe(Shopper, "eshop-pro")));
        var again = await Subscribe(Shopper, "eshop-pro");

        var ids = new List<int>();
        foreach (var r in responses.Append(again))
        {
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
            ids.Add((await Body(r)).GetProperty("subscription").GetProperty("id").GetInt32());
        }
        Assert.AreEqual(1, ids.Distinct().Count());
        Assert.AreEqual(1, Maxio.Count("POST", "/customers.json"));
        Assert.AreEqual(1, Maxio.Count("POST", "/subscriptions.json"));
        Assert.AreEqual(1, Maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task SubscribeWhoseConnectionDropsAfterMaxioActedConvergesOnTheCreatedSubscription()
    {
        Maxio.DropResponseAfterCommit("POST", "/subscriptions.json");

        var response = await Subscribe(Shopper, "basic-plan");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        Assert.AreEqual(1, Maxio.Count("POST", "/subscriptions.json")); // never re-sent
        Assert.AreEqual(1, Maxio.SubscriptionCount);

        var repeat = await Subscribe(Shopper, "basic-plan");
        Assert.AreEqual((await Body(response)).GetProperty("subscription").GetProperty("id").GetInt32(),
            (await Body(repeat)).GetProperty("subscription").GetProperty("id").GetInt32());
        Assert.AreEqual(1, Maxio.Count("POST", "/subscriptions.json"));
    }

    [TestMethod]
    public async Task CustomerCreateDroppedAfterMaxioActedConverges()
    {
        Maxio.DropResponseAfterCommit("POST", "/customers.json");

        var response = await Subscribe(Shopper, "eshop-pro");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        Assert.AreEqual(1, Maxio.CustomerCount);
    }

    [TestMethod]
    public async Task SubscribeToAPlanOutsideTheFamilyIsRejectedWithoutWrites()
    {
        foreach (var plan in new[] { "not-a-plan", "old-plan", "" })
        {
            var response = await Subscribe(Shopper, plan);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, plan);
        }
        Assert.AreEqual(0, Maxio.Count("POST", "/"));
    }

    [TestMethod]
    public async Task ProviderRefusalSurfacesAs422WithTheProvidersReason()
    {
        // Pretend the site needs a card: the subscription create is refused by Maxio.
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.RelationshipInvoicing = true;
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        (await client.GetAsync("api/subscription-plans")).EnsureSuccessStatusCode();
        (await Subscribe(client, "eshop-pro")).EnsureSuccessStatusCode(); // caches "remittance"
        factory.Maxio.RelationshipInvoicing = false; // now the fake expects "invoice" and refuses

        var refused = await Subscribe(client, "basic-plan");

        Assert.AreEqual((HttpStatusCode)422, refused.StatusCode);
        StringAssert.Contains(await refused.Content.ReadAsStringAsync(), "No payment method was on file");
    }

    [TestMethod]
    public async Task MySubscriptionsIsEmptyAndCreatesNothingForANewShopper()
    {
        var response = await Shopper.GetAsync("api/my-subscriptions");

        response.EnsureSuccessStatusCode();
        Assert.AreEqual(0, (await Body(response)).GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(0, Maxio.CustomerCount);
    }

    [TestMethod]
    public async Task SubscribeSwitchCancelLifecycle()
    {
        var client = Shopper;
        var id = (await Body(await Subscribe(client, "eshop-pro"))).GetProperty("subscription").GetProperty("id").GetInt32();

        var mine = await Body(await client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(id, mine.GetProperty("subscriptions")[0].GetProperty("id").GetInt32());

        var switches = await Task.WhenAll(
            client.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = "basic-plan" }),
            client.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = "basic-plan" }));
        foreach (var s in switches)
        {
            Assert.AreEqual(HttpStatusCode.OK, s.StatusCode, await s.Content.ReadAsStringAsync());
            Assert.AreEqual("basic-plan", (await Body(s)).GetProperty("subscription").GetProperty("planHandle").GetString());
        }
        Assert.AreEqual(1, Maxio.Count("POST", $"/subscriptions/{id}/migrations.json"));

        var cancels = await Task.WhenAll(
            client.PostAsync($"api/subscriptions/{id}/cancel", null),
            client.PostAsync($"api/subscriptions/{id}/cancel", null));
        foreach (var c in cancels)
        {
            Assert.AreEqual(HttpStatusCode.OK, c.StatusCode, await c.Content.ReadAsStringAsync());
            var sub = (await Body(c)).GetProperty("subscription");
            Assert.AreEqual("canceled", sub.GetProperty("state").GetString());
            Assert.IsFalse(sub.GetProperty("isActive").GetBoolean());
            Assert.AreEqual(JsonValueKind.Null, sub.GetProperty("nextBillingAt").ValueKind);
        }
        Assert.AreEqual(1, Maxio.Count("DELETE", $"/subscriptions/{id}.json"));

        var switchCanceled = await client.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = "eshop-pro" });
        Assert.AreEqual(HttpStatusCode.Conflict, switchCanceled.StatusCode);

        // A canceled subscription is not "held": subscribing again starts a new one.
        var resubscribed = await Body(await Subscribe(client, "eshop-pro"));
        Assert.AreNotEqual(id, resubscribed.GetProperty("subscription").GetProperty("id").GetInt32());
    }

    [TestMethod]
    public async Task AShopperCannotTouchSomeoneElsesSubscription()
    {
        (await Subscribe(Shopper, "eshop-pro")).EnsureSuccessStatusCode();
        var foreign = Maxio.SeedForeignSubscription();

        var cancel = await Shopper.PostAsync($"api/subscriptions/{foreign}/cancel", null);
        var change = await Shopper.PostAsJsonAsync($"api/subscriptions/{foreign}/switch", new { planHandle = "basic-plan" });

        Assert.AreEqual(HttpStatusCode.NotFound, cancel.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, change.StatusCode);
        Assert.AreEqual(0, Maxio.Count("DELETE", "/"));
        Assert.AreEqual(0, Maxio.Count("POST", $"/subscriptions/{foreign}"));
    }

    [TestMethod]
    public void HostRefusesToStartWithoutMaxioCredentials()
    {
        using var factory = new SubscriptionApiFactory(new Dictionary<string, string?> { ["Maxio:ApiKey"] = "" });

        var ex = Assert.ThrowsException<OptionsValidationException>(() => factory.CreateClient());
        StringAssert.Contains(ex.Message, "Maxio:ApiKey");
    }
}
