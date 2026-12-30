using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private const string DemoReference = "eshop-user:demouser@microsoft.com";
    private static FakeMaxio Maxio => ProgramTest.Maxio;

    [TestInitialize]
    public void ResetFake() => Maxio.Reset();

    private static HttpClient Client(string? token = null)
    {
        var client = ProgramTest.NewClient;
        if (token is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(object value) => new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private static async Task<JsonNode> ReadJson(HttpResponseMessage response) => JsonNode.Parse(await response.Content.ReadAsStringAsync())!;

    [TestMethod]
    public async Task EndpointsRequireAToken()
    {
        var client = Client();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" }))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions/1/switch", Json(new { planHandle = "eshop-pro" }))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions/1/cancel", null)).StatusCode);
        Assert.AreEqual(0, Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsTheFamilysActivePlansFromTheConfiguredBaseUrl()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();
        var body = await ReadJson(response);

        var handles = body["plans"]!.AsArray().Select(p => (string)p!["handle"]!).ToList();
        CollectionAssert.AreEquivalent(new[] { "eshop-pro", "basic-plan" }, handles); // archived plan excluded
        var pro = body["plans"]!.AsArray().First(p => (string)p!["handle"]! == "eshop-pro")!;
        Assert.AreEqual(299m, (decimal)pro["price"]!);
        Assert.AreEqual("month", (string)pro["intervalUnit"]!);
        Assert.IsFalse((bool)body["isTruncated"]!);

        // Maxio:BaseUrl is used verbatim and the family is addressed by handle, never by a numeric id.
        var listing = Maxio.Requests.FirstOrDefault(r => r.Uri.AbsolutePath.StartsWith("/product_families/"));
        if (listing.Uri is not null) // plans may already be cached by an earlier test in this host
        {
            Assert.AreEqual("maxio.test.invalid", listing.Uri.Host);
            StringAssert.Contains(Uri.UnescapeDataString(listing.Uri.AbsolutePath), "handle:eshop-subscribe");
        }
    }

    [TestMethod]
    public async Task SubscribeCreatesTheCustomerAndAnActiveSubscription()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var body = await ReadJson(response);
        Assert.IsTrue((bool)body["created"]!);
        var subscription = body["subscription"]!;
        Assert.AreEqual("eshop-pro", (string)subscription["planHandle"]!);
        Assert.AreEqual(299m, (decimal)subscription["price"]!);
        Assert.AreEqual("active", (string)subscription["state"]!);
        Assert.IsTrue((bool)subscription["isActive"]!);
        Assert.IsNotNull((string?)subscription["nextBillingAt"]);

        var customerBody = JsonNode.Parse(Maxio.Bodies(HttpMethod.Post, "/customers.json").Single()!)!["customer"]!;
        Assert.AreEqual(DemoReference, (string)customerBody["reference"]!);
        Assert.AreEqual("demouser@microsoft.com", (string)customerBody["email"]!);
        Assert.IsFalse(string.IsNullOrEmpty((string?)customerBody["first_name"]));
        Assert.IsFalse(string.IsNullOrEmpty((string?)customerBody["last_name"]));

        var subscriptionBody = JsonNode.Parse(Maxio.Bodies(HttpMethod.Post, "/subscriptions.json").Single()!)!["subscription"]!;
        Assert.AreEqual("eshop-pro", (string)subscriptionBody["product_handle"]!);
        Assert.AreEqual((int)Maxio.Customers.Single()["id"]!, (int)subscriptionBody["customer_id"]!);
        Assert.AreEqual("remittance", (string)subscriptionBody["payment_collection_method"]!);
        StringAssert.StartsWith((string)subscriptionBody["reference"]!, DemoReference + ":eshop-pro:");
    }

    [TestMethod]
    public async Task ConcurrentAndRepeatedSubscribesCreateExactlyOneCustomerAndSubscription()
    {
        Maxio.CreateSubscriptionDelay = TimeSpan.FromMilliseconds(300);
        var token = ApiTokenHelper.GetNormalUserToken();

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ =>
            Client(token).PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" }))));
        var again = await Client(token).PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" }));

        Assert.IsTrue(responses.All(r => r.IsSuccessStatusCode), "every caller gets the success");
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        var ids = new HashSet<int>();
        foreach (var r in responses.Append(again))
            ids.Add((int)(await ReadJson(r))["subscription"]!["id"]!);
        Assert.AreEqual(1, ids.Count);
        Assert.AreEqual(1, Maxio.Customers.Count);
        Assert.AreEqual(1, Maxio.Subscriptions.Count);
        Assert.AreEqual(1, Maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task ADroppedConnectionAfterMaxioCommittedIsReportedAsSuccess()
    {
        Maxio.DropConnectionAfterCreateSubscription = true;

        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Json(new { planHandle = "basic-plan" }));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("basic-plan", (string)(await ReadJson(response))["subscription"]!["planHandle"]!);
        Assert.AreEqual(1, Maxio.Subscriptions.Count);
        Assert.AreEqual(1, Maxio.Count(HttpMethod.Post, "/subscriptions.json"), "the SDK must not resend the write");
    }

    [TestMethod]
    public async Task ARaceLostToAnotherInstanceConvergesOnTheWinnersSubscription()
    {
        // Another app instance creates the same subscription (same reference) between our find and our write.
        Maxio.BeforeCreateSubscription = input =>
        {
            if (!Maxio.Subscriptions.Any())
            {
                var customer = Maxio.Customers.Single();
                Maxio.AddSubscription((int)customer["id"]!, DemoReference, "eshop-pro", reference: (string)input["reference"]!);
            }
        };

        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual((int)Maxio.Subscriptions.Single()["id"]!, (int)(await ReadJson(response))["subscription"]!["id"]!);
    }

    [TestMethod]
    public async Task SubscribingToAPlanOutsideTheFamilyIsRejectedWithoutAnyWrite()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());

        var unknown = await client.PostAsync("api/subscriptions", Json(new { planHandle = "not-a-plan" }));
        var archived = await client.PostAsync("api/subscriptions", Json(new { planHandle = "old-plan" }));
        var missing = await client.PostAsync("api/subscriptions", Json(new { }));

        Assert.AreEqual(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, archived.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.AreEqual(0, Maxio.Requests.Count(r => r.Method != HttpMethod.Get));
    }

    [TestMethod]
    public async Task MySubscriptionsIsEmptyForANewShopperAndCreatesNothing()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/my-subscriptions");

        response.EnsureSuccessStatusCode();
        Assert.AreEqual(0, (await ReadJson(response))["subscriptions"]!.AsArray().Count);
        Assert.AreEqual(0, Maxio.Requests.Count(r => r.Method != HttpMethod.Get));
    }

    [TestMethod]
    public async Task MySubscriptionsListsOnlyTheCallersSubscriptions()
    {
        var me = Maxio.AddCustomer(DemoReference);
        Maxio.AddSubscription((int)me["id"]!, DemoReference, "eshop-pro");
        var other = Maxio.AddCustomer("eshop-user:someone-else@example.com");
        Maxio.AddSubscription((int)other["id"]!, "eshop-user:someone-else@example.com", "basic-plan");

        var body = await ReadJson(await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/my-subscriptions"));

        var list = body["subscriptions"]!.AsArray();
        Assert.AreEqual(1, list.Count);
        Assert.AreEqual("eshop-pro", (string)list[0]!["planHandle"]!);
    }

    [TestMethod]
    public async Task SwitchMovesTheSubscriptionToTheNewPlanOnce()
    {
        var me = Maxio.AddCustomer(DemoReference);
        var id = (int)Maxio.AddSubscription((int)me["id"]!, DemoReference, "eshop-pro")["id"]!;
        var client = Client(ApiTokenHelper.GetNormalUserToken());

        var first = await client.PostAsync($"api/subscriptions/{id}/switch", Json(new { planHandle = "basic-plan" }));
        var repeat = await client.PostAsync($"api/subscriptions/{id}/switch", Json(new { planHandle = "basic-plan" }));

        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
        Assert.AreEqual("basic-plan", (string)(await ReadJson(first))["subscription"]!["planHandle"]!);
        Assert.AreEqual("basic-plan", (string)(await ReadJson(repeat))["subscription"]!["planHandle"]!);
        var puts = Maxio.Bodies(HttpMethod.Put, $"/subscriptions/{id}.json");
        Assert.AreEqual(1, puts.Count, "a repeat finds the subscription already on the plan");
        Assert.AreEqual("basic-plan", (string)JsonNode.Parse(puts[0]!)!["subscription"]!["product_handle"]!);
    }

    [TestMethod]
    public async Task ASubscriptionOfAnotherShopperCannotBeSwitchedOrCanceled()
    {
        Maxio.AddCustomer(DemoReference);
        var other = Maxio.AddCustomer("eshop-user:someone-else@example.com");
        var id = (int)Maxio.AddSubscription((int)other["id"]!, "eshop-user:someone-else@example.com", "eshop-pro")["id"]!;
        var client = Client(ApiTokenHelper.GetNormalUserToken());

        var switched = await client.PostAsync($"api/subscriptions/{id}/switch", Json(new { planHandle = "basic-plan" }));
        var canceled = await client.PostAsync($"api/subscriptions/{id}/cancel", null);

        Assert.AreEqual(HttpStatusCode.NotFound, switched.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, canceled.StatusCode);
        Assert.AreEqual(0, Maxio.Requests.Count(r => r.Method != HttpMethod.Get));
    }

    [TestMethod]
    public async Task CancelEndsTheSubscriptionImmediatelyAndIsIdempotent()
    {
        var me = Maxio.AddCustomer(DemoReference);
        var id = (int)Maxio.AddSubscription((int)me["id"]!, DemoReference, "eshop-pro")["id"]!;
        var client = Client(ApiTokenHelper.GetNormalUserToken());

        var first = await client.PostAsync($"api/subscriptions/{id}/cancel", null);
        var repeat = await client.PostAsync($"api/subscriptions/{id}/cancel", null);

        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
        var body = await ReadJson(first);
        Assert.AreEqual("canceled", (string)body["subscription"]!["state"]!);
        Assert.IsFalse((bool)body["subscription"]!["isActive"]!);
        var deletes = Maxio.Bodies(HttpMethod.Delete, $"/subscriptions/{id}.json");
        Assert.AreEqual(1, deletes.Count);
        // An immediate cancel: the SDK sends an empty/JSON-null body, never cancel_at_end_of_period / scheduled_cancellation_at.
        Assert.IsTrue(string.IsNullOrEmpty(deletes[0]) || deletes[0] == "null", $"unexpected cancel body [{deletes[0]}]");
    }

    [TestMethod]
    public async Task ACanceledSubscriptionCannotSwitchPlans()
    {
        var me = Maxio.AddCustomer(DemoReference);
        var id = (int)Maxio.AddSubscription((int)me["id"]!, DemoReference, "eshop-pro", state: "canceled")["id"]!;

        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync($"api/subscriptions/{id}/switch", Json(new { planHandle = "basic-plan" }));

        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        Assert.AreEqual(0, Maxio.Count(HttpMethod.Put, "/subscriptions/"));
    }

    [TestMethod]
    public async Task AProviderOutageIsA502WithACallerSafeMessage()
    {
        await using var factory = ProgramTest.CreateFactory(new Dictionary<string, string?> { ["Maxio:ProductFamilyHandle"] = "uncached-family" });
        Maxio.ProductsStatus = HttpStatusCode.InternalServerError;
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.IsFalse(text.Contains("maxio.test.invalid"), "no provider URL leaks to the caller");
        Assert.IsFalse(text.Contains("Exception"), "no exception type leaks to the caller");
    }

    [TestMethod]
    public void TheHostRefusesToStartWithoutAMaxioApiKey()
    {
        using var factory = ProgramTest.CreateFactory(new Dictionary<string, string?> { ["Maxio:ApiKey"] = "" });

        var ex = Assert.ThrowsException<Microsoft.Extensions.Options.OptionsValidationException>(() => factory.CreateClient());
        StringAssert.Contains(ex.Message, "Maxio:ApiKey");
    }
}
