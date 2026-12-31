using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("GET", "api/my-subscriptions")]
    public async Task RequiresAToken(string method, string route)
    {
        using var api = await SubscriptionApi.StartAsync();

        var response = await api.ClientFor(null).SendAsync(new HttpRequestMessage(new HttpMethod(method), route)
        {
            Content = method == "POST" ? new StringContent("{}", Encoding.UTF8, "application/json") : null
        });

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, api.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task RejectsATokenOfADeletedUser()
    {
        using var api = await SubscriptionApi.StartAsync();

        var response = await api.ClientFor("gone@example.com").GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsPlansOfTheConfiguredFamilyFromTheConfiguredBaseUrl()
    {
        using var api = await SubscriptionApi.StartAsync();
        var archived = FakeMaxio.Product("old", "Old Plan", 100);
        archived["archived_at"] = "2020-01-01T00:00:00Z";
        api.Maxio.Products.Add(archived);

        var plans = await ReadAsync<ListSubscriptionPlansResponse>(await api.Client.GetAsync("api/subscription-plans"));

        CollectionAssert.AreEqual(new[] { "pro", "basic" }, plans.SubscriptionPlans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(299m, plans.SubscriptionPlans[0].Price);
        Assert.AreEqual("month", plans.SubscriptionPlans[0].IntervalUnit);
        Assert.IsFalse(plans.IsTruncated);
        StringAssert.StartsWith(api.Maxio.Requests.Single().Uri.AbsoluteUri, "https://maxio.invalid/prefix/product_families/");
    }

    [TestMethod]
    public async Task ReadsEveryPageOfPlans()
    {
        using var api = await SubscriptionApi.StartAsync();
        api.Maxio.Products.AddRange(Enumerable.Range(0, 250).Select(i => FakeMaxio.Product($"p{i}", $"Plan {i}", 100)));

        var plans = await ReadAsync<ListSubscriptionPlansResponse>(await api.Client.GetAsync("api/subscription-plans"));

        Assert.AreEqual(252, plans.SubscriptionPlans.Count);
        Assert.AreEqual(2, api.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task SaysSoWhenThePlanListIsCutShort()
    {
        using var api = await SubscriptionApi.StartAsync();
        api.Maxio.Products.AddRange(Enumerable.Range(0, 5000).Select(i => FakeMaxio.Product($"p{i}", $"Plan {i}", 100)));

        var plans = await ReadAsync<ListSubscriptionPlansResponse>(await api.Client.GetAsync("api/subscription-plans"));

        Assert.IsTrue(plans.IsTruncated);
        Assert.AreEqual(5000, plans.SubscriptionPlans.Count);
        // A plan that may exist beyond the cut is not reported as non-existent.
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await api.SubscribeAsync("beyond-the-cut")).StatusCode);
    }

    [TestMethod]
    public async Task SubscribesAndShowsTheSubscriptionInTheAccount()
    {
        using var api = await SubscriptionApi.StartAsync();

        var response = await api.SubscribeAsync("pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var created = await ReadAsync<CreateSubscriptionResponse>(response);
        Assert.AreEqual("Created", created.Status);
        Assert.AreEqual("pro", created.Subscription!.PlanHandle);
        Assert.AreEqual("Pro Plan", created.Subscription.PlanName);
        Assert.AreEqual(299m, created.Subscription.Price);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.AreEqual(new DateTimeOffset(2027, 1, 31, 15, 0, 0, TimeSpan.Zero), created.Subscription.NextBillingDate);

        var mine = await ReadAsync<ListMySubscriptionsResponse>(await api.Client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(created.Subscription.Id, mine.Subscriptions.Single().Id);

        var customer = api.Maxio.Customers.Single();
        Assert.AreEqual(api.CustomerReference, (string?)customer["reference"]);
        Assert.AreEqual(api.UserName, (string?)customer["email"]);
        var sent = JsonNode.Parse(api.Maxio.Requests.Single(r => r.Uri.AbsolutePath.EndsWith("/subscriptions.json") && r.Method == HttpMethod.Post).Body!)!["subscription"]!;
        Assert.AreEqual($"{api.CustomerReference}:pro:1", (string?)sent["reference"]);
        Assert.AreEqual("remittance", (string?)sent["payment_collection_method"]);
    }

    [TestMethod]
    public async Task ReturnsTheExistingSubscriptionWhenRepeated()
    {
        using var api = await SubscriptionApi.StartAsync();
        var first = await ReadAsync<CreateSubscriptionResponse>(await api.SubscribeAsync("pro"));

        var response = await api.SubscribeAsync("PRO");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var second = await ReadAsync<CreateSubscriptionResponse>(response);
        Assert.AreEqual("AlreadySubscribed", second.Status);
        Assert.AreEqual(first.Subscription!.Id, second.Subscription!.Id);
        Assert.AreEqual(1, api.Maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task CreatesOneCustomerAndOneSubscriptionForConcurrentRequests()
    {
        using var api = await SubscriptionApi.StartAsync();
        api.Maxio.WriteLatency = TimeSpan.FromMilliseconds(300);

        var responses = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => api.SubscribeAsync("pro")));

        Assert.AreEqual(1, api.Maxio.CustomerPosts);
        Assert.AreEqual(1, api.Maxio.SubscriptionPosts);
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(19, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        var ids = (await Task.WhenAll(responses.Select(ReadAsync<CreateSubscriptionResponse>))).Select(r => r.Subscription!.Id);
        Assert.AreEqual(1, ids.Distinct().Count());
    }

    [TestMethod]
    public async Task SharesOneCustomerBetweenConcurrentRequestsForDifferentPlans()
    {
        using var api = await SubscriptionApi.StartAsync();
        api.Maxio.WriteLatency = TimeSpan.FromMilliseconds(300);

        var responses = await Task.WhenAll(api.SubscribeAsync("pro"), api.SubscribeAsync("basic"));

        Assert.IsTrue(responses.All(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(1, api.Maxio.CustomerPosts);
        Assert.AreEqual(2, api.Maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task FindsTheSubscriptionAtMaxioWhenTheLocalClaimIsGone()
    {
        // What a restart on the in-memory database looks like: Maxio remembers, we do not.
        using var api = await SubscriptionApi.StartAsync();
        api.Maxio.Customers.Add(new JsonObject { ["id"] = 7, ["reference"] = api.CustomerReference });
        api.Maxio.Subscriptions.Add(new JsonObject
        {
            ["id"] = 8, ["customer_id"] = 7, ["state"] = "past_due", ["reference"] = $"{api.CustomerReference}:pro:1",
            ["product"] = FakeMaxio.Product("pro", "Pro Plan", 29900)
        });

        var response = await api.SubscribeAsync("pro");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(8, (await ReadAsync<CreateSubscriptionResponse>(response)).Subscription!.Id);
        Assert.AreEqual(0, api.Maxio.CustomerPosts + api.Maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task AllowsSubscribingAgainAfterCancellation()
    {
        using var api = await SubscriptionApi.StartAsync();
        await api.SubscribeAsync("pro");
        api.Maxio.Subscriptions.Single()["state"] = "canceled";

        var response = await api.SubscribeAsync("pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual($"{api.CustomerReference}:pro:2", (string?)api.Maxio.Subscriptions[1]["reference"]);
        var mine = await ReadAsync<ListMySubscriptionsResponse>(await api.Client.GetAsync("api/my-subscriptions"));
        CollectionAssert.AreEqual(new[] { "active", "canceled" }, mine.Subscriptions.Select(s => s.State).ToArray());
        Assert.IsNull(mine.Subscriptions[1].NextBillingDate);
    }

    [TestMethod]
    public async Task RefusesPlansOutsideTheOfferAndEmptyRequests()
    {
        using var api = await SubscriptionApi.StartAsync();

        Assert.AreEqual(HttpStatusCode.NotFound, (await api.SubscribeAsync("someone-elses-plan")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await api.SubscribeAsync(null)).StatusCode);
        var malformed = await api.Client.PostAsync("api/subscriptions", new StringContent("{", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.AreEqual(0, api.Maxio.CustomerPosts + api.Maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ShowsAnEmptyListToAShopperMaxioDoesNotKnow()
    {
        using var api = await SubscriptionApi.StartAsync();

        var mine = await ReadAsync<ListMySubscriptionsResponse>(await api.Client.GetAsync("api/my-subscriptions"));

        Assert.AreEqual(0, mine.Subscriptions.Count);
        Assert.AreEqual(0, api.Maxio.CustomerPosts);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.IsTrue(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {body}");
        return body.FromJson<T>()!;
    }
}
