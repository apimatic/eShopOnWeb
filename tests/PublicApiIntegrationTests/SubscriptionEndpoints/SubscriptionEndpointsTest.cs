using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly TimeSpan PastGrace = TimeSpan.FromMinutes(3);

    private SubscriptionTestHost _host = null!;
    private FakeMaxio Maxio => _host.Maxio;

    [TestInitialize]
    public void Initialize() => _host = new SubscriptionTestHost();

    [TestCleanup]
    public void Cleanup() => _host.Dispose();

    [TestMethod]
    public async Task AllEndpointsRequireAToken()
    {
        var anonymous = _host.ClientFor(null);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await anonymous.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" })).StatusCode);
        Assert.AreEqual(0, Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsOnlyPlansOnOffer()
    {
        var list = await GetAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        CollectionAssert.AreEqual(new[] { "pro", "basic", "card-only" }, list.SubscriptionPlans.Select(p => p.Handle).ToArray());
        var pro = list.SubscriptionPlans[0];
        Assert.AreEqual(29900, pro.PriceInCents);
        Assert.AreEqual(299m, pro.Price);
        Assert.AreEqual("USD", pro.Currency);
        Assert.AreEqual("month", pro.IntervalUnit);
        Assert.IsTrue(list.SubscriptionPlans[2].RequiresPaymentMethod);
        Assert.IsFalse(list.IsPartial);
    }

    [TestMethod]
    public async Task ListsPlansWithoutCurrencyWhenTheSiteCannotBeRead()
    {
        Maxio.Before = r => FakeMaxio.Is(r, HttpMethod.Get, "/site.json") ? new HttpResponseMessage(HttpStatusCode.Forbidden) : null;

        var list = await GetAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        Assert.AreEqual(3, list.SubscriptionPlans.Count);
        Assert.IsNull(list.SubscriptionPlans[0].Currency);
    }

    [TestMethod]
    public async Task SaysSoWhenThePlanListIsCutShort()
    {
        Maxio.Products.Clear();
        Maxio.Products.AddRange(Enumerable.Range(1, 2001).Select(i => new FakeProduct(i, $"plan-{i}", 100)));

        var list = await GetAsync<ListSubscriptionPlansResponse>("api/subscription-plans");
        var beyondTheCap = await _host.SubscribeAsync("plan-2001");

        Assert.AreEqual(2000, list.SubscriptionPlans.Count);
        Assert.IsTrue(list.IsPartial);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, beyondTheCap.StatusCode);
    }

    [TestMethod]
    public async Task SubscribesAndShowsTheSubscription()
    {
        Assert.AreEqual(0, (await GetAsync<ListMySubscriptionsResponse>("api/my-subscriptions")).Subscriptions.Count);

        var response = await _host.SubscribeAsync("pro");
        var created = await ReadAsync<CreateSubscriptionResponse>(response);

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual("Created", created.Outcome);
        Assert.AreEqual("pro", created.Subscription!.PlanHandle);
        Assert.AreEqual(299m, created.Subscription.Price);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.AreEqual(new DateTimeOffset(2027, 1, 31, 0, 0, 0, TimeSpan.Zero), created.Subscription.NextBillingDate);

        using var body = JsonDocument.Parse(Maxio.LastSubscriptionBody);
        var sent = body.RootElement.GetProperty("subscription");
        Assert.AreEqual("pro", sent.GetProperty("product_handle").GetString());
        Assert.AreEqual("remittance", sent.GetProperty("payment_collection_method").GetString());

        var mine = await GetAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(created.Subscription.Id, mine.Subscriptions.Single().Id);
        Assert.IsTrue(Maxio.Requests.All(r => r.Uri.ToString().StartsWith("https://maxio.invalid/prefix/")), "Maxio:BaseUrl is used as it is");
    }

    [TestMethod]
    public async Task BillsByInvoiceOnTheLegacyArchitecture()
    {
        Maxio.RelationshipInvoicing = false;

        await _host.SubscribeAsync("pro");

        StringAssert.Contains(Maxio.LastSubscriptionBody, "\"payment_collection_method\":\"invoice\"");
    }

    [TestMethod]
    public async Task RepeatingARequestReturnsTheSameSubscription()
    {
        var first = await ReadAsync<CreateSubscriptionResponse>(await _host.SubscribeAsync("pro"));
        var repeat = await _host.SubscribeAsync("pro");
        var second = await ReadAsync<CreateSubscriptionResponse>(repeat);

        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
        Assert.AreEqual("AlreadySubscribed", second.Outcome);
        Assert.AreEqual(first.Subscription!.Id, second.Subscription!.Id);
        Assert.AreEqual(1, Maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task SimultaneousRequestsCreateOneCustomerAndOneSubscription()
    {
        Maxio.CreateDelay = TimeSpan.FromMilliseconds(300);

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => _host.SubscribeAsync("pro")));
        var results = await Task.WhenAll(responses.Select(ReadAsync<CreateSubscriptionResponse>));

        Assert.AreEqual(1, Maxio.CustomerPosts);
        Assert.AreEqual(1, Maxio.SubscriptionPosts);
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(7, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, results.Select(r => r.Subscription!.Id).Distinct().Count());
    }

    [TestMethod]
    public async Task ADifferentPlanIsADifferentSubscription()
    {
        await _host.SubscribeAsync("pro");
        var other = await _host.SubscribeAsync("basic");

        Assert.AreEqual(HttpStatusCode.Created, other.StatusCode);
        Assert.AreEqual(1, Maxio.CustomerPosts);
        Assert.AreEqual(2, Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task SubscribingAgainAfterACancellationCreatesANewSubscription()
    {
        await _host.SubscribeAsync("pro");
        Maxio.Subscriptions[0].State = "canceled";

        var again = await _host.SubscribeAsync("pro");
        var mine = await GetAsync<ListMySubscriptionsResponse>("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Created, again.StatusCode);
        Assert.AreEqual(2, Maxio.Subscriptions.Select(s => s.Reference).Distinct().Count());
        CollectionAssert.AreEqual(new[] { "active", "canceled" }, mine.Subscriptions.Select(s => s.State).ToArray());
        Assert.IsNull(mine.Subscriptions[1].NextBillingDate);
    }

    [TestMethod]
    [DataRow("""{"planHandle":"no-such-plan"}""", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":"retired"}""", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":" "}""", HttpStatusCode.BadRequest)]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("{not json", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":"card-only"}""", HttpStatusCode.UnprocessableEntity)]
    public async Task RefusesBadRequestsWithoutWritingAnything(string json, HttpStatusCode expected)
    {
        var response = await _host.Shopper().PostAsync("api/subscriptions", new StringContent(json, Encoding.UTF8, "application/json"));

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, Maxio.CustomerPosts + Maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ASubscriptionStillBeingCreatedDoesNotCountAsHeld()
    {
        await _host.SubscribeAsync("basic");
        var customerId = Maxio.Subscriptions[0].CustomerId;
        Maxio.AddSubscription(customerId, "from-elsewhere", "pro", "pending");
        var listed = 0;
        // The provider refuses it in the end, and the record disappears.
        Maxio.After = r =>
        {
            if (FakeMaxio.Is(r, HttpMethod.Get, $"/customers/{customerId}/subscriptions.json") && ++listed == 2)
            {
                Maxio.Subscriptions.RemoveAll(s => s.State == "pending");
            }
        };

        var response = await _host.SubscribeAsync("pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
    }

    [TestMethod]
    public async Task ALostResponseToACreateIsLookedUp()
    {
        Maxio.After = r => { if (r.Method == HttpMethod.Post) throw new HttpRequestException("connection reset"); };

        var response = await _host.SubscribeAsync("pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, Maxio.CustomerPosts);
        Assert.AreEqual(1, Maxio.SubscriptionPosts);
        Assert.AreEqual(BillingClaimStatus.Completed, _host.Claims("subscription").Single().Status);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(500)]
    [DataRow(503)]
    public async Task AnUnclearCreateIsSentOnceAndSettledLater(int status)
    {
        Maxio.Before = r => !FakeMaxio.Is(r, HttpMethod.Post, "/subscriptions.json") ? null
            : status == 0 ? throw new HttpRequestException("connection reset")
            : new HttpResponseMessage((HttpStatusCode)status);

        var response = await _host.SubscribeAsync("pro");
        var repeat = await _host.SubscribeAsync("pro");

        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode);
        Assert.AreEqual("AwaitingConfirmation", (await ReadAsync<CreateSubscriptionResponse>(response)).Outcome);
        Assert.AreEqual(HttpStatusCode.Accepted, repeat.StatusCode);
        Assert.AreEqual(1, Maxio.SubscriptionPosts);
        Assert.AreEqual(BillingClaimStatus.Unknown, _host.Claims("subscription").Single().Status);

        Assert.AreEqual(0, await _host.SweepAsync(), "too early to conclude anything");
        _host.Clock.Advance(PastGrace);
        Assert.AreEqual(1, await _host.SweepAsync());
        Assert.AreEqual(0, _host.Claims("subscription").Count);

        Maxio.Before = null;
        Assert.AreEqual(HttpStatusCode.Created, (await _host.SubscribeAsync("pro")).StatusCode);
    }

    [TestMethod]
    public async Task ACreateThatLandsLateIsConfirmedBySweep()
    {
        string? body = null;
        Maxio.Before = r =>
        {
            if (!FakeMaxio.Is(r, HttpMethod.Post, "/subscriptions.json")) return null;
            body = r.Body;
            throw new HttpRequestException("connection reset");
        };
        await _host.SubscribeAsync("pro");
        using var sent = JsonDocument.Parse(body!);
        Maxio.AddSubscription(sent.RootElement.GetProperty("subscription").GetProperty("customer_id").GetInt32(),
            sent.RootElement.GetProperty("subscription").GetProperty("reference").GetString(), "pro", "active");

        _host.Clock.Advance(PastGrace);
        Assert.AreEqual(1, await _host.SweepAsync());

        Assert.AreEqual(BillingClaimStatus.Completed, _host.Claims("subscription").Single().Status);
        Assert.AreEqual(HttpStatusCode.OK, (await _host.SubscribeAsync("pro")).StatusCode);
        Assert.AreEqual(1, Maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task AnUnclearCustomerStopsBeforeTheSubscriptionAndCanBeRepeated()
    {
        Maxio.Before = r => FakeMaxio.Is(r, HttpMethod.Post, "/customers.json") ? throw new HttpRequestException("connection reset") : null;

        var response = await _host.SubscribeAsync("pro");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.AreEqual(1, Maxio.CustomerPosts);
        Assert.AreEqual(0, Maxio.SubscriptionPosts);
        Assert.AreEqual(BillingClaimStatus.Unknown, _host.Claims("customer").Single().Status);

        Maxio.Before = null;
        Assert.AreEqual(HttpStatusCode.Created, (await _host.SubscribeAsync("pro")).StatusCode);
    }

    [TestMethod]
    public async Task ARefusalIsPassedOnAndCanBeRepeated()
    {
        Maxio.Before = r => FakeMaxio.Is(r, HttpMethod.Post, "/subscriptions.json")
            ? FakeMaxio.Json(HttpStatusCode.UnprocessableEntity, """{"errors":["Plan is not available."]}""")
            : null;

        var refused = await _host.SubscribeAsync("pro");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        StringAssert.Contains(await refused.Content.ReadAsStringAsync(), "Plan is not available.");
        Assert.AreEqual(0, _host.Claims("subscription").Count);

        Maxio.Before = null;
        Assert.AreEqual(HttpStatusCode.Created, (await _host.SubscribeAsync("pro")).StatusCode);
    }

    [TestMethod]
    [DataRow(401, null, HttpStatusCode.BadGateway)]
    [DataRow(500, null, HttpStatusCode.BadGateway)]
    [DataRow(200, """{"customer":"nonsense"}""", HttpStatusCode.BadGateway)]
    [DataRow(429, null, HttpStatusCode.ServiceUnavailable)]
    public async Task AFailedCustomerLookupIsNotTakenForAMissingCustomer(int status, string? body, HttpStatusCode expected)
    {
        Maxio.Before = r => FakeMaxio.Is(r, HttpMethod.Get, "/customers/lookup.json")
            ? FakeMaxio.Json((HttpStatusCode)status, body ?? "{}")
            : null;

        var mine = await _host.Shopper().GetAsync("api/my-subscriptions");
        var subscribe = await _host.SubscribeAsync("pro");
        var message = await mine.Content.ReadAsStringAsync();

        Assert.AreEqual(expected, mine.StatusCode);
        Assert.AreEqual(expected, subscribe.StatusCode);
        Assert.AreEqual(0, Maxio.CustomerPosts);
        Assert.IsFalse(message.Contains("maxio", StringComparison.OrdinalIgnoreCase), "no internals on the wire");
    }

    private async Task<T> GetAsync<T>(string path)
    {
        var response = await _host.Shopper().GetAsync(path);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        return await ReadAsync<T>(response);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<T>())!;
}
