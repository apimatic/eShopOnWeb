using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresABearerToken(string method, string path)
    {
        using var api = new SubscriptionApiFactory();

        var response = await api.NewAnonymousClient().SendAsync(new HttpRequestMessage(new HttpMethod(method), path));

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, api.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsTheConfiguredFamilyUsingTheBaseUrlAndApiKey()
    {
        using var api = new SubscriptionApiFactory();
        var (client, _) = await api.NewShopperAsync();

        var json = await ReadJson(await client.GetAsync("api/subscription-plans"), HttpStatusCode.OK);

        var plans = json.GetProperty("subscriptionPlans").EnumerateArray().ToList();
        CollectionAssert.AreEqual(new[] { "basic-plan", "pro-plan" },
            plans.Select(p => p.GetProperty("handle").GetString()).ToArray());
        Assert.AreEqual(299.00m, plans[1].GetProperty("price").GetDecimal());
        Assert.IsFalse(json.GetProperty("truncated").GetBoolean());

        var sent = api.Maxio.Requests.Single();
        StringAssert.StartsWith(sent.Uri.ToString(), "http://maxio.test/api-root/product_families/");
        Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-api-key:x")), sent.Authorization);
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItInTheAccount()
    {
        using var api = new SubscriptionApiFactory();
        var (client, userName) = await api.NewShopperAsync();

        var created = await ReadJson(await Subscribe(client, "pro-plan"), HttpStatusCode.Created);
        var repeated = await ReadJson(await Subscribe(client, "pro-plan"), HttpStatusCode.OK);
        var mine = await ReadJson(await client.GetAsync("api/my-subscriptions"), HttpStatusCode.OK);

        var subscription = created.GetProperty("subscription");
        Assert.AreEqual("pro-plan", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual(299.00m, subscription.GetProperty("price").GetDecimal());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual("2030-01-01T00:00:00+00:00", subscription.GetProperty("nextBillingAt").GetString());
        Assert.IsTrue(repeated.GetProperty("alreadySubscribed").GetBoolean());
        Assert.AreEqual(subscription.GetProperty("id").GetInt32(),
            mine.GetProperty("subscriptions").EnumerateArray().Single().GetProperty("id").GetInt32());
        Assert.AreEqual(1, api.Maxio.CustomerCreates);
        Assert.AreEqual(1, api.Maxio.SubscriptionCreates);
        Assert.AreEqual(userName, api.Maxio.Customers.Single().Key);
        var sentSubscription = api.Maxio.Requests.Single(r => r.Uri.AbsolutePath.EndsWith("/subscriptions.json") && r.Method == HttpMethod.Post);
        StringAssert.Contains(sentSubscription.Body, "\"payment_collection_method\":\"remittance\"");
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        using var api = new SubscriptionApiFactory();
        var (client, _) = await api.NewShopperAsync();
        api.Maxio.WriteDelay = TimeSpan.FromMilliseconds(400);

        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Subscribe(client, "pro-plan")));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(5, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, api.Maxio.CustomerCreates);
        Assert.AreEqual(1, api.Maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task RefusesAPlanThatIsNotOfferedWithoutWritingAnything()
    {
        using var api = new SubscriptionApiFactory();
        var (client, _) = await api.NewShopperAsync();

        Assert.AreEqual(HttpStatusCode.NotFound, (await Subscribe(client, "retired-plan")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Subscribe(client, null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest,
            (await client.PostAsync("api/subscriptions", new StringContent("{not json", Encoding.UTF8, "application/json"))).StatusCode);
        Assert.AreEqual(0, api.Maxio.CustomerCreates + api.Maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task ListingSubscriptionsNeverCreatesACustomer()
    {
        using var api = new SubscriptionApiFactory();
        var (client, _) = await api.NewShopperAsync();

        var mine = await ReadJson(await client.GetAsync("api/my-subscriptions"), HttpStatusCode.OK);

        Assert.AreEqual(0, mine.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(0, api.Maxio.CustomerCreates);
    }

    [TestMethod]
    public async Task FindsTheSubscriptionWhenTheReplyToTheCreateIsLost()
    {
        using var api = new SubscriptionApiFactory();
        var (client, _) = await api.NewShopperAsync();
        api.Maxio.SubscriptionFault = WriteFault.DropAfterWriting;

        var json = await ReadJson(await Subscribe(client, "pro-plan"), HttpStatusCode.Created);

        Assert.AreEqual(api.Maxio.Subscriptions.Single().Id, json.GetProperty("subscription").GetProperty("id").GetInt32());
        Assert.AreEqual(1, api.Maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task ContinuesWhenTheReplyToTheCustomerCreateIsLost()
    {
        using var api = new SubscriptionApiFactory();
        var (client, _) = await api.NewShopperAsync();
        api.Maxio.CustomerFault = WriteFault.DropAfterWriting;

        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe(client, "pro-plan")).StatusCode);
        Assert.AreEqual(1, api.Maxio.CustomerCreates);
    }

    [TestMethod]
    public async Task ReportsAnUnconfirmedCreateAndDoesNotRepeatItStraightAway()
    {
        using var api = new SubscriptionApiFactory();
        var (client, _) = await api.NewShopperAsync();
        api.Maxio.SubscriptionFault = WriteFault.DropWithoutWriting;

        var first = await ReadJson(await Subscribe(client, "pro-plan"), HttpStatusCode.Accepted);
        api.Maxio.SubscriptionFault = WriteFault.None;
        var second = await Subscribe(client, "pro-plan");

        Assert.AreEqual(JsonValueKind.Null, first.GetProperty("subscription").ValueKind);
        Assert.AreEqual(HttpStatusCode.Accepted, second.StatusCode);
        Assert.AreEqual(1, api.Maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task PassesOnARejectionAndAllowsAnotherAttempt()
    {
        using var api = new SubscriptionApiFactory();
        var (client, _) = await api.NewShopperAsync();
        api.Maxio.SubscriptionFault = WriteFault.Reject;

        var rejected = await ReadJson(await Subscribe(client, "pro-plan"), HttpStatusCode.UnprocessableEntity);
        api.Maxio.SubscriptionFault = WriteFault.None;
        var retried = await Subscribe(client, "pro-plan");

        StringAssert.Contains(rejected.GetProperty("Message").GetString(), "A payment method is required.");
        Assert.AreEqual(HttpStatusCode.Created, retried.StatusCode);
    }

    [TestMethod]
    public async Task SubscribesAgainAfterACancellation()
    {
        using var api = new SubscriptionApiFactory();
        var (client, _) = await api.NewShopperAsync();
        await Subscribe(client, "pro-plan");
        api.Maxio.Subscriptions.Single().State = "canceled";

        var response = await Subscribe(client, "pro-plan");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(2, api.Maxio.Subscriptions.Select(s => s.Reference).Distinct().Count());
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Unauthorized)]
    [DataRow(HttpStatusCode.NotFound)]
    public async Task HidesProviderDetailsWhenMaxioFails(HttpStatusCode providerStatus)
    {
        using var api = new SubscriptionApiFactory();
        var (client, _) = await api.NewShopperAsync();
        api.Maxio.PlanListStatus = providerStatus;

        var response = await client.GetAsync("api/subscription-plans");

        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse(body.Contains("maxio.test"), body);
    }

    [TestMethod]
    [DataRow("Maxio:ApiKey")]
    [DataRow("Maxio:ProductFamilyHandle")]
    public void DoesNotStartWithoutARequiredSetting(string key)
    {
        using var api = new SubscriptionApiFactory(key, " ");

        var failure = Assert.ThrowsException<OptionsValidationException>(() => api.NewAnonymousClient());

        StringAssert.Contains(failure.Message, key);
    }

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string? planHandle) =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    private static async Task<JsonElement> ReadJson(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, response.StatusCode, body);
        return JsonDocument.Parse(body).RootElement;
    }
}
