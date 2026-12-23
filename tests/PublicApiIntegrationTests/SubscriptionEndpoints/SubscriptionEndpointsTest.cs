using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private const string Customers = "/customers.json";
    private const string Subscriptions = "/subscriptions.json";

    private SubscriptionTestHost _host = null!;
    private FakeMaxio Maxio => _host.Maxio;

    [TestInitialize]
    public void Initialize() => _host = new SubscriptionTestHost();

    [TestCleanup]
    public void Cleanup() => _host.Dispose();

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient client, string? plan = "gold") =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle = plan });

    private static async Task<CreateSubscriptionResponse> ReadAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!;

    private static async Task<List<SubscriptionDto>> MySubscriptionsAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions"))!.Subscriptions;

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresAToken(string method, string route)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), route);
        if (method == "POST") request.Content = JsonContent.Create(new { planHandle = "gold" });

        var response = await _host.CreateAnonymousClient().SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task RefusesATokenWhoseUserNoLongerExists()
    {
        var response = await SubscribeAsync(_host.CreateClientFor("nobody@example.com"));

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsOfferedPlansOnly()
    {
        var client = await _host.CreateShopperAsync();

        var response = await client.GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        CollectionAssert.AreEqual(new[] { "gold", "silver" }, response!.SubscriptionPlans.Select(p => p.Handle).ToArray());
        var gold = response.SubscriptionPlans[0];
        Assert.AreEqual(299.00m, gold.Price);
        Assert.AreEqual(1, gold.Interval);
        Assert.AreEqual("month", gold.IntervalUnit);
        Assert.IsFalse(response.IsTruncated);
    }

    [TestMethod]
    public async Task SaysSoWhenThePlanListIsCutShort()
    {
        Maxio.EndlessCatalog = true;
        var client = await _host.CreateShopperAsync();

        var response = await client.GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");
        var subscribe = await SubscribeAsync(client);

        Assert.IsTrue(response!.IsTruncated);
        Assert.AreEqual(2000, response.SubscriptionPlans.Count);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, subscribe.StatusCode);
    }

    [TestMethod]
    public async Task SubscribesAndShowsTheSubscriptionInTheAccount()
    {
        var client = await _host.CreateShopperAsync();
        Assert.AreEqual(0, (await MySubscriptionsAsync(client)).Count);

        var response = await SubscribeAsync(client);

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var body = await ReadAsync(response);
        Assert.AreEqual("Created", body.Status);
        Assert.AreEqual("gold", body.Subscription!.PlanHandle);
        Assert.AreEqual(299.00m, body.Subscription.Price);
        Assert.AreEqual("USD", body.Subscription.Currency);
        Assert.AreEqual("active", body.Subscription.State);
        Assert.AreEqual(DateTimeOffset.Parse(FakeMaxio.NextBilling), body.Subscription.NextBillingDate);
        var mine = (await MySubscriptionsAsync(client)).Single();
        Assert.AreEqual(body.Subscription.Id, mine.Id);
    }

    [TestMethod]
    [DataRow(true, "remittance")]
    [DataRow(false, "invoice")]
    public async Task AsksToBeInvoicedTheWayTheSiteSupports(bool relationshipInvoicing, string expected)
    {
        Maxio.RelationshipInvoicing = relationshipInvoicing;

        var response = await SubscribeAsync(await _host.CreateShopperAsync());

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(expected, Maxio.Subscriptions.Single().CollectionMethod);
    }

    [TestMethod]
    public async Task SubscribesEvenIfTheSiteCannotBeRead()
    {
        Maxio.Fail("/site.json", Fault.Status, HttpStatusCode.Forbidden);

        var response = await SubscribeAsync(await _host.CreateShopperAsync());

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("GOLD")]
    [DataRow("retired")]
    [DataRow("not-in-this-family")]
    public async Task RefusesAPlanThatIsNotOffered(string? plan)
    {
        var response = await SubscribeAsync(await _host.CreateShopperAsync(), plan);

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, Maxio.Requests.Count(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task RefusesAMalformedBody()
    {
        var client = await _host.CreateShopperAsync();

        var response = await client.PostAsync("api/subscriptions",
            new StringContent("{", System.Text.Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        Maxio.WriteDelay = TimeSpan.FromMilliseconds(300);
        var client = await _host.CreateShopperAsync();

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => SubscribeAsync(client)));

        Assert.AreEqual(1, Maxio.Count(HttpMethod.Post, Customers));
        Assert.AreEqual(1, Maxio.Count(HttpMethod.Post, Subscriptions));
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(9, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        var bodies = await Task.WhenAll(responses.Select(ReadAsync));
        Assert.AreEqual(1, bodies.Select(b => b.Subscription!.Id).Distinct().Count());
    }

    [TestMethod]
    public async Task RepeatingWithDifferentCasingOfTheUserNameFindsTheSameSubscription()
    {
        var user = await _host.CreateUserAsync();
        await SubscribeAsync(_host.CreateClientFor(user));

        var response = await SubscribeAsync(_host.CreateClientFor(user.ToUpperInvariant()));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("AlreadySubscribed", (await ReadAsync(response)).Status);
        Assert.AreEqual(1, Maxio.Customers.Count);
        Assert.AreEqual(1, Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task RecognisesAHeldPlanThatOnlyMaxioKnowsAbout()
    {
        var client = await _host.CreateShopperAsync();
        await SubscribeAsync(client, "silver"); // Creates the customer.
        Maxio.Subscriptions.Add(new FakeMaxio.Subscription(7, Maxio.Customers[0].Id, "made-elsewhere", "gold") { State = "past_due" });

        var response = await SubscribeAsync(client);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(7, (await ReadAsync(response)).Subscription!.Id);
    }

    [TestMethod]
    public async Task ShoppersOnlySeeTheirOwnSubscriptions()
    {
        await SubscribeAsync(await _host.CreateShopperAsync());
        var other = await _host.CreateShopperAsync();
        await SubscribeAsync(other, "silver");

        Assert.AreEqual("silver", (await MySubscriptionsAsync(other)).Single().PlanHandle);
        Assert.AreEqual(2, Maxio.Customers.Count);
    }

    [TestMethod]
    public async Task CanSubscribeAgainAfterACancellation()
    {
        var client = await _host.CreateShopperAsync();
        await SubscribeAsync(client);
        Maxio.Subscriptions[0].State = "canceled";

        var response = await SubscribeAsync(client);

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(2, Maxio.Subscriptions.Select(s => s.Reference).Distinct().Count());
        var ended = (await MySubscriptionsAsync(client)).Single(s => s.State == "canceled");
        Assert.IsNull(ended.NextBillingDate);
    }

    [TestMethod]
    [DataRow(Customers, Fault.ConnectionLostAfterWrite)]
    [DataRow(Customers, Fault.UnreadableAnswerAfterWrite)]
    [DataRow(Subscriptions, Fault.ConnectionLostAfterWrite)]
    [DataRow(Subscriptions, Fault.UnreadableAnswerAfterWrite)]
    public async Task FindsAWriteThatLandedAlthoughItsAnswerWasLost(string path, Fault fault)
    {
        var client = await _host.CreateShopperAsync();
        Maxio.FailPosts(path, fault);

        var response = await SubscribeAsync(client);

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, Maxio.Count(HttpMethod.Post, path));
        Assert.AreEqual(1, Maxio.Customers.Count);
        Assert.AreEqual(1, Maxio.Subscriptions.Count);
    }

    [TestMethod]
    [DataRow(Customers, false)]
    [DataRow(Customers, true)]
    [DataRow(Subscriptions, false)]
    [DataRow(Subscriptions, true)]
    public async Task KeepsAnUnknownOutcomePendingUntilItIsSettled(string path, bool landsLate)
    {
        var client = await _host.CreateShopperAsync();
        Maxio.FailPosts(path, Fault.ConnectionLostBeforeWrite);

        var first = await SubscribeAsync(client);
        var second = await SubscribeAsync(client);

        Assert.AreEqual(HttpStatusCode.Accepted, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.Accepted, second.StatusCode);
        Assert.AreEqual("Pending", (await ReadAsync(second)).Status);
        Assert.AreEqual(1, Maxio.Count(HttpMethod.Post, path), "a write in doubt must not be sent again");

        Maxio.Faults.Clear();
        if (landsLate) Maxio.LandLate(path);
        _host.AdvanceClock(TimeSpan.FromSeconds(31));
        await _host.SettleAbandonedClaimsAsync();
        var third = await SubscribeAsync(client);

        var alreadyThere = landsLate && path == Subscriptions;
        Assert.AreEqual(alreadyThere ? HttpStatusCode.OK : HttpStatusCode.Created, third.StatusCode);
        Assert.AreEqual(landsLate ? 1 : 2, Maxio.Count(HttpMethod.Post, path));
        Assert.AreEqual(1, Maxio.Customers.Count);
        Assert.AreEqual(1, Maxio.Subscriptions.Count);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.ServiceUnavailable)]
    [DataRow(HttpStatusCode.TooManyRequests)]
    [DataRow(HttpStatusCode.InternalServerError)]
    public async Task NeverResendsAWrite(HttpStatusCode status)
    {
        Maxio.FailPosts(Subscriptions, Fault.Status, status);

        await SubscribeAsync(await _host.CreateShopperAsync());

        Assert.AreEqual(1, Maxio.Count(HttpMethod.Post, Subscriptions));
    }

    [TestMethod]
    [DataRow(Customers, """{"errors":["Email: is invalid"]}""", "Email: is invalid")]
    [DataRow(Customers, """{"errors":{"customer":"is blocked"}}""", "is blocked")]
    [DataRow(Subscriptions, """{"errors":["A payment method is required"]}""", "A payment method is required")]
    [DataRow(Subscriptions, "<html>proxy</html>", "rejected")]
    public async Task ReportsARejectionAndAllowsAnotherAttempt(string path, string body, string expected)
    {
        var client = await _host.CreateShopperAsync();
        Maxio.FailPosts(path, Fault.Status, HttpStatusCode.UnprocessableEntity, body);

        var rejected = await SubscribeAsync(client);
        Maxio.Faults.Clear();
        var retried = await SubscribeAsync(client);

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        StringAssert.Contains(await rejected.Content.ReadAsStringAsync(), expected);
        Assert.AreEqual(HttpStatusCode.Created, retried.StatusCode);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Unauthorized, HttpStatusCode.BadGateway)]
    [DataRow(HttpStatusCode.NotFound, HttpStatusCode.BadGateway)]
    [DataRow(HttpStatusCode.BadGateway, HttpStatusCode.ServiceUnavailable)]
    public async Task HidesProviderFailuresOfReads(HttpStatusCode provider, HttpStatusCode expected)
    {
        Maxio.Fail("/products.json", Fault.Status, provider, "secret detail");

        var response = await (await _host.CreateShopperAsync()).GetAsync("api/subscription-plans");

        Assert.AreEqual(expected, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.IsFalse(body.Contains("secret detail") || body.Contains("maxio", StringComparison.OrdinalIgnoreCase), body);
    }

    [TestMethod]
    public async Task AFailedLookupIsNotMistakenForAMissingCustomer()
    {
        Maxio.Fail("/customers/lookup.json", Fault.Status, HttpStatusCode.OK, "<html>gateway</html>");

        var response = await SubscribeAsync(await _host.CreateShopperAsync());

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.AreEqual(0, Maxio.Requests.Count(r => r.Method == HttpMethod.Post));
    }
}

[TestClass]
public class MaxioSettingsTest
{
    [TestMethod]
    [DataRow("https://proxy.invalid/maxio/v1", "https://proxy.invalid/maxio/v1/product_families/handle%3Atest-family/products.json")]
    [DataRow("", "https://not-a-real-site.chargify.com/product_families/handle%3Atest-family/products.json")]
    public async Task UsesTheBaseUrlVerbatimOrDerivesItFromTheSubdomain(string baseUrl, string expected)
    {
        using var host = new SubscriptionTestHost(new() { ["Maxio:BaseUrl"] = baseUrl });

        var response = await (await host.CreateShopperAsync()).GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        Assert.AreEqual(expected, host.Maxio.Requests.Single().Uri.GetLeftPart(UriPartial.Path));
    }

    [TestMethod]
    [DataRow("Maxio:ApiKey", " ")]
    [DataRow("Maxio:ProductFamilyHandle", "")]
    [DataRow("Maxio:BaseUrl", "not a url")]
    public void RefusesToStartWithoutValidSettings(string key, string value)
    {
        using var host = new SubscriptionTestHost(new() { [key] = value });

        var exception = Assert.ThrowsException<OptionsValidationException>(() => host.CreateAnonymousClient());

        StringAssert.Contains(exception.Message, key);
    }
}
