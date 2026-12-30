using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private MaxioTestApplication _app = null!;

    [TestInitialize]
    public void Init() => _app = new MaxioTestApplication();

    [TestCleanup]
    public void Cleanup() => _app.Dispose();

    private HttpClient Shopper() => _app.ClientFor(ApiTokenHelper.GetNormalUserToken());
    private HttpClient OtherShopper() => _app.ClientFor(ApiTokenHelper.GetAdminUserToken());

    private static async Task<JsonNode> Body(HttpResponseMessage response) =>
        JsonNode.Parse(await response.Content.ReadAsStringAsync())!;

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string plan) =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle = plan });

    // ------------------------------------------------------------ auth

    [TestMethod]
    public async Task EveryRouteRequiresAToken()
    {
        var anonymous = _app.CreateClient();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(anonymous, "gold")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("api/subscriptions/1/switch", new { planHandle = "gold" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.PostAsync("api/subscriptions/1/cancel", null)).StatusCode);
        Assert.AreEqual(0, _app.Maxio.Requests.Count);
    }

    // ------------------------------------------------------------ plans

    [TestMethod]
    public async Task PlansListsTheConfiguredFamilysNonArchivedProducts()
    {
        var response = await Shopper().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await Body(response);
        var handles = body["plans"]!.AsArray().Select(p => (string)p!["handle"]!).ToArray();
        CollectionAssert.AreEqual(new[] { "silver", "gold" }, handles);
        Assert.AreEqual(false, (bool)body["truncated"]!);
        Assert.AreEqual(5000, (long)body["plans"]![1]!["priceInCents"]!);
        Assert.IsTrue(_app.Maxio.Requests.Any(r => r.Path == "/product_families/handle:test-family/products.json"));
    }

    // ------------------------------------------------------------ subscribe

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndSubscriptionAndConfirmsPlanPriceStateAndNextBilling()
    {
        var response = await Subscribe(Shopper(), "gold");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var body = await Body(response);
        Assert.AreEqual(true, (bool)body["created"]!);
        var sub = body["subscription"]!;
        Assert.AreEqual("gold", (string)sub["planHandle"]!);
        Assert.AreEqual(5000, (long)sub["priceInCents"]!);
        Assert.AreEqual("active", (string)sub["state"]!);
        Assert.IsNotNull((string?)sub["nextBillingAt"]);

        Assert.AreEqual(1, _app.Maxio.Customers.Count);
        Assert.AreEqual(1, _app.Maxio.Subscriptions.Count);
        var customer = _app.Maxio.Customers.Values.Single();
        StringAssert.StartsWith((string)customer["reference"]!, "eshop-");

        var createBody = JsonNode.Parse(_app.Maxio.Requests.Single(r => r.Method == HttpMethod.Post && r.Path == "/subscriptions.json").Body!)!;
        Assert.AreEqual("gold", (string)createBody["subscription"]!["product_handle"]!);
        Assert.AreEqual("remittance", (string)createBody["subscription"]!["payment_collection_method"]!);
    }

    [TestMethod]
    public async Task SubscribeRepeatedReturnsTheSameSubscriptionWithoutCreatingAnother()
    {
        var client = Shopper();
        var first = await Body(await Subscribe(client, "gold"));
        var second = await Subscribe(client, "gold");

        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var body = await Body(second);
        Assert.AreEqual(false, (bool)body["created"]!);
        Assert.AreEqual((int)first["subscription"]!["id"]!, (int)body["subscription"]!["id"]!);
        Assert.AreEqual(1, _app.Maxio.CreateSubscriptionCalls);
        Assert.AreEqual(1, _app.Maxio.CreateCustomerCalls);
    }

    [TestMethod]
    public async Task SubscribeDoubleClickCreatesExactlyOneCustomerAndSubscription()
    {
        _app.Maxio.CreateSubscriptionDelay = System.TimeSpan.FromMilliseconds(300);
        var client = Shopper();

        var responses = await Task.WhenAll(Subscribe(client, "gold"), Subscribe(client, "gold"), Subscribe(client, "gold"));

        CollectionAssert.AreEquivalent(
            new[] { HttpStatusCode.Created, HttpStatusCode.OK, HttpStatusCode.OK },
            responses.Select(r => r.StatusCode).ToArray());
        var ids = await Task.WhenAll(responses.Select(async r => (int)(await Body(r))["subscription"]!["id"]!));
        Assert.AreEqual(1, ids.Distinct().Count());
        Assert.AreEqual(1, _app.Maxio.CreateCustomerCalls);
        Assert.AreEqual(1, _app.Maxio.CreateSubscriptionCalls);
        Assert.AreEqual(1, _app.Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task SubscribeWhoseConnectionDropsAfterMaxioCommittedAnswersSuccess()
    {
        _app.Maxio.DropConnectionAfterNextSubscriptionCreate = true;

        var response = await Subscribe(Shopper(), "gold");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("gold", (string)(await Body(response))["subscription"]!["planHandle"]!);
        Assert.AreEqual(1, _app.Maxio.CreateSubscriptionCalls, "a POST must not be resent");
        Assert.AreEqual(1, _app.Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task SubscribeToAPlanNotOfferedIsRejectedBeforeAnyWrite()
    {
        var unknown = await Subscribe(Shopper(), "platinum");
        var archived = await Subscribe(Shopper(), "retired");
        var missing = await Shopper().PostAsJsonAsync("api/subscriptions", new { });

        Assert.AreEqual(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, archived.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.AreEqual(0, _app.Maxio.CreateCustomerCalls);
        Assert.AreEqual(0, _app.Maxio.CreateSubscriptionCalls);
    }

    [TestMethod]
    public async Task SubscribeDeclinedByMaxioReturns422WithTheReasonAndNoLeak()
    {
        _app.Maxio.DeclineNextSubscriptionCreate = "No payment method was on file for the $50.00 balance";

        var response = await Subscribe(Shopper(), "gold");

        Assert.AreEqual((HttpStatusCode)422, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        StringAssert.Contains(text, "No payment method was on file");
        Assert.IsFalse(text.Contains("maxio.invalid"), "the provider URL must not reach the caller");
        Assert.IsFalse(text.Contains("ApiException"), "SDK type names must not reach the caller");
        Assert.AreEqual(0, _app.Maxio.Subscriptions.Count);
    }

    // ------------------------------------------------------------ my subscriptions

    [TestMethod]
    public async Task MySubscriptionsWithoutACustomerIsEmptyAndCreatesNothing()
    {
        var response = await Shopper().GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(0, (await Body(response))["subscriptions"]!.AsArray().Count);
        Assert.AreEqual(0, _app.Maxio.CreateCustomerCalls);
    }

    [TestMethod]
    public async Task MySubscriptionsShowsOnlyTheCallersSubscriptions()
    {
        await Subscribe(Shopper(), "gold");
        await Subscribe(OtherShopper(), "silver");

        var mine = await Body(await Shopper().GetAsync("api/my-subscriptions"));
        var theirs = await Body(await OtherShopper().GetAsync("api/my-subscriptions"));

        Assert.AreEqual("gold", (string)mine["subscriptions"]!.AsArray().Single()!["planHandle"]!);
        Assert.AreEqual("silver", (string)theirs["subscriptions"]!.AsArray().Single()!["planHandle"]!);
    }

    // ------------------------------------------------------------ switch

    [TestMethod]
    public async Task SwitchMovesTheSubscriptionToTheNewPlanAndARepeatIsANoOp()
    {
        var client = Shopper();
        var id = (int)(await Body(await Subscribe(client, "gold")))["subscription"]!["id"]!;

        var first = await client.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = "silver" });
        var repeat = await client.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { newPlanHandle = "silver" });

        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        var firstBody = await Body(first);
        Assert.AreEqual(true, (bool)firstBody["changed"]!);
        Assert.AreEqual("silver", (string)firstBody["subscription"]!["planHandle"]!);
        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
        Assert.AreEqual(false, (bool)(await Body(repeat))["changed"]!);
        Assert.AreEqual(1, _app.Maxio.MigrateCalls);
        Assert.AreEqual("silver", _app.Maxio.Subscriptions[id].ProductHandle);

        var migration = JsonNode.Parse(_app.Maxio.Requests.Single(r => r.Path.EndsWith("/migrations.json")).Body!)!["migration"]!;
        Assert.AreEqual(true, (bool)migration["preserve_period"]!);
    }

    [TestMethod]
    public async Task SwitchToAPlanNotOfferedOrOnAnotherShoppersSubscriptionIsRefused()
    {
        var id = (int)(await Body(await Subscribe(Shopper(), "gold")))["subscription"]!["id"]!;

        var unknownPlan = await Shopper().PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = "platinum" });
        var notMine = await OtherShopper().PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = "silver" });

        Assert.AreEqual(HttpStatusCode.BadRequest, unknownPlan.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, notMine.StatusCode);
        Assert.AreEqual(0, _app.Maxio.MigrateCalls);
        Assert.AreEqual("gold", _app.Maxio.Subscriptions[id].ProductHandle);
    }

    [TestMethod]
    public async Task SwitchOnACanceledSubscriptionIsAConflict()
    {
        var client = Shopper();
        var id = (int)(await Body(await Subscribe(client, "gold")))["subscription"]!["id"]!;
        await client.PostAsync($"api/subscriptions/{id}/cancel", null);

        var response = await client.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = "silver" });

        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        Assert.AreEqual(0, _app.Maxio.MigrateCalls);
    }

    // ------------------------------------------------------------ cancel

    [TestMethod]
    public async Task CancelEndsTheSubscriptionAndARepeatIsANoOp()
    {
        var client = Shopper();
        var id = (int)(await Body(await Subscribe(client, "gold")))["subscription"]!["id"]!;

        var first = await client.PostAsync($"api/subscriptions/{id}/cancel", null);
        var repeat = await client.PostAsync($"api/subscriptions/{id}/cancel", null);

        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        var body = await Body(first);
        Assert.AreEqual("canceled", (string)body["subscription"]!["state"]!);
        Assert.AreEqual(false, (bool)body["subscription"]!["isActive"]!);
        Assert.AreEqual(true, (bool)body["changed"]!);
        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
        Assert.AreEqual(false, (bool)(await Body(repeat))["changed"]!);
        Assert.AreEqual(1, _app.Maxio.CancelCalls);
    }

    [TestMethod]
    public async Task CancelAnsweredAlreadyCanceledAfterItLandedIsSuccess()
    {
        var client = Shopper();
        var id = (int)(await Body(await Subscribe(client, "gold")))["subscription"]!["id"]!;
        _app.Maxio.AnswerAlreadyCanceledAfterNextCancel = true;

        var response = await client.PostAsync($"api/subscriptions/{id}/cancel", null);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("canceled", (string)(await Body(response))["subscription"]!["state"]!);
    }

    [TestMethod]
    public async Task CancelOfAnotherShoppersOrUnknownSubscriptionIsNotFound()
    {
        var id = (int)(await Body(await Subscribe(Shopper(), "gold")))["subscription"]!["id"]!;

        var notMine = await OtherShopper().PostAsync($"api/subscriptions/{id}/cancel", null);
        var unknown = await Shopper().PostAsync("api/subscriptions/424242/cancel", null);

        Assert.AreEqual(HttpStatusCode.NotFound, notMine.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.AreEqual(0, _app.Maxio.CancelCalls);
        Assert.AreEqual("active", _app.Maxio.Subscriptions[id].State);
    }

    [TestMethod]
    public async Task ResubscribingAfterCancelCreatesANewSubscription()
    {
        var client = Shopper();
        var first = (int)(await Body(await Subscribe(client, "gold")))["subscription"]!["id"]!;
        await client.PostAsync($"api/subscriptions/{first}/cancel", null);

        var again = await Subscribe(client, "gold");

        Assert.AreEqual(HttpStatusCode.Created, again.StatusCode);
        Assert.AreNotEqual(first, (int)(await Body(again))["subscription"]!["id"]!);
    }
}
