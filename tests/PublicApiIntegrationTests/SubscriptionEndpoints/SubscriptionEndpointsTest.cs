using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionPlanEndpoints;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly TimeSpan PastAbandonment = TimeSpan.FromMinutes(3);

    private BillingTestHost _host = null!;
    private HttpClient _client = null!;

    private FakeMaxio Maxio => _host.Maxio;

    [TestInitialize]
    public void Initialize()
    {
        _host = new BillingTestHost();
        _client = _host.ClientFor(_host.UserName);
    }

    [TestCleanup]
    public void Cleanup() => _host.Dispose();

    private Task<HttpResponseMessage> SubscribeAsync(string planHandle, HttpClient? client = null) =>
        (client ?? _client).PostAsJsonAsync("api/subscriptions", new { planHandle });

    private async Task<CreateSubscriptionResponse> SubscribeAsync(string planHandle, HttpStatusCode expected)
    {
        var response = await SubscribeAsync(planHandle);
        Assert.AreEqual(expected, response.StatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!;
    }

    private async Task<ListMySubscriptionsResponse> MySubscriptionsAsync(HttpClient? client = null) =>
        (await (client ?? _client).GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions"))!;

    private int CustomerPosts => Maxio.Count(HttpMethod.Post, "/customers.json");
    private int SubscriptionPosts => Maxio.Count(HttpMethod.Post, "/subscriptions.json");

    [TestMethod]
    public async Task RefusesAnonymousCallers()
    {
        var anonymous = _host.CreateClient();

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync("pro", anonymous)).StatusCode);
        Assert.AreEqual(0, Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsCurrentPlansOfTheConfiguredFamily()
    {
        var response = await _client.GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        CollectionAssert.AreEqual(new[] { "pro", "basic", "card-only" }, response!.SubscriptionPlans.Select(p => p.Handle).ToArray());
        var pro = response.SubscriptionPlans[0];
        Assert.AreEqual("Pro Plan", pro.Name);
        Assert.AreEqual(299.00m, pro.Price);
        Assert.AreEqual(29900, pro.PriceInCents);
        Assert.AreEqual("USD", pro.Currency);
        Assert.AreEqual(1, pro.Interval);
        Assert.AreEqual("month", pro.IntervalUnit);
        Assert.IsTrue(response.SubscriptionPlans[2].RequiresPaymentMethod);
        Assert.IsFalse(response.Truncated);
    }

    [TestMethod]
    public async Task SaysSoWhenThePlanListIsCutShort()
    {
        // Every page is full, so the end is never reached.
        var page = string.Join(",", Enumerable.Range(0, 200).Select(i => FakeMaxio.Product($"p{i}", "P", 100).ToJsonString()).Select(p => "{\"product\":" + p + "}"));
        Maxio.Answer(HttpMethod.Get, "/products.json", HttpStatusCode.OK, $"[{page}]");

        var response = await _client.GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        Assert.IsTrue(response!.Truncated);
        Assert.AreEqual(HttpStatusCode.BadGateway, (await SubscribeAsync("pro")).StatusCode, "must not claim the plan does not exist");
    }

    [TestMethod]
    public async Task SubscribesAndShowsTheSubscription()
    {
        var created = await SubscribeAsync("pro", HttpStatusCode.Created);

        Assert.AreEqual("created", created.Status);
        Assert.AreEqual("pro", created.Subscription!.PlanHandle);
        Assert.AreEqual("Pro Plan", created.Subscription.PlanName);
        Assert.AreEqual(299.00m, created.Subscription.Price);
        Assert.AreEqual("USD", created.Subscription.Currency);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.AreEqual(DateTimeOffset.Parse("2030-02-01T00:00:00Z"), created.Subscription.NextBillingDate);

        var customer = Maxio.Customers.Single();
        Assert.AreEqual(_host.UserName, (string?)customer["reference"]);
        Assert.AreEqual(_host.UserName, (string?)customer["email"]);

        var mine = (await MySubscriptionsAsync()).Subscriptions.Single();
        Assert.AreEqual(created.Subscription.Id, mine.Id);
        Assert.AreEqual("active", mine.State);
    }

    [TestMethod]
    [DataRow(true, "remittance")]
    [DataRow(false, "invoice")]
    public async Task AsksForAnInvoiceBecauseNoCardIsCaptured(bool relationshipInvoicing, string expected)
    {
        Maxio.RelationshipInvoicing = relationshipInvoicing;

        await SubscribeAsync("pro", HttpStatusCode.Created);

        var sent = Maxio.Requests.Single(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/subscriptions.json").Body!["subscription"]!;
        Assert.AreEqual(expected, (string?)sent["payment_collection_method"]);
    }

    [TestMethod]
    public async Task SubscribesWithoutTheSiteDetails()
    {
        Maxio.Answer(HttpMethod.Get, "/site.json", HttpStatusCode.NotFound);

        var created = await SubscribeAsync("pro", HttpStatusCode.Created);

        Assert.IsNull(created.Subscription!.Currency);
    }

    [TestMethod]
    public async Task RepeatingARequestReturnsTheSameSubscription()
    {
        var first = await SubscribeAsync("pro", HttpStatusCode.Created);
        var second = await SubscribeAsync("pro", HttpStatusCode.OK);

        Assert.AreEqual("already_subscribed", second.Status);
        Assert.AreEqual(first.Subscription!.Id, second.Subscription!.Id);
        Assert.AreEqual(1, CustomerPosts);
        Assert.AreEqual(1, SubscriptionPosts);
    }

    [TestMethod]
    public async Task SimultaneousRequestsCreateOneCustomerAndOneSubscription()
    {
        Maxio.WriteDelay = TimeSpan.FromMilliseconds(300);

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => SubscribeAsync("pro")));

        var bodies = await Task.WhenAll(responses.Select(r => r.Content.ReadFromJsonAsync<CreateSubscriptionResponse>()));
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(7, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, bodies.Select(b => b!.Subscription!.Id).Distinct().Count());
        Assert.AreEqual(1, CustomerPosts);
        Assert.AreEqual(1, SubscriptionPosts);
    }

    [TestMethod]
    public async Task TheSameUserLoggedInWithOtherCasingIsTheSameCustomer()
    {
        await SubscribeAsync("pro", HttpStatusCode.Created);

        var response = await SubscribeAsync("pro", _host.ClientFor(_host.UserName.ToUpperInvariant()));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(1, CustomerPosts);
    }

    [TestMethod]
    public async Task AnotherPlanIsAnotherSubscriptionOfTheSameCustomer()
    {
        await SubscribeAsync("pro", HttpStatusCode.Created);
        await SubscribeAsync("basic", HttpStatusCode.Created);

        Assert.AreEqual(1, CustomerPosts);
        CollectionAssert.AreEquivalent(new[] { "pro", "basic" }, (await MySubscriptionsAsync()).Subscriptions.Select(s => s.PlanHandle).ToArray());
    }

    [TestMethod]
    public async Task UsersSeeOnlyTheirOwnSubscriptions()
    {
        await SubscribeAsync("pro", HttpStatusCode.Created);

        var other = await MySubscriptionsAsync(_host.ClientFor("other-" + _host.UserName));

        Assert.AreEqual(0, other.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ACanceledSubscriptionCanBeReplaced()
    {
        var first = await SubscribeAsync("pro", HttpStatusCode.Created);
        Maxio.Subscriptions.Single()["state"] = "canceled";

        var second = await SubscribeAsync("pro", HttpStatusCode.Created);

        Assert.AreNotEqual(first.Subscription!.Id, second.Subscription!.Id);
        var mine = (await MySubscriptionsAsync()).Subscriptions;
        CollectionAssert.AreEqual(new[] { true, false }, mine.Select(s => s.IsLive).ToArray());
        Assert.IsNull(mine[1].NextBillingDate);
    }

    [TestMethod]
    [DataRow("nope", HttpStatusCode.NotFound)]
    [DataRow("PRO", HttpStatusCode.NotFound)]
    [DataRow("retired", HttpStatusCode.NotFound)]
    [DataRow("card-only", HttpStatusCode.UnprocessableEntity)]
    [DataRow(" ", HttpStatusCode.BadRequest)]
    [DataRow(null, HttpStatusCode.BadRequest)]
    public async Task RefusesPlansThatAreNotOnOffer(string? planHandle, HttpStatusCode expected)
    {
        Assert.AreEqual(expected, (await SubscribeAsync(planHandle!)).StatusCode);
        Assert.AreEqual(0, CustomerPosts + SubscriptionPosts);
    }

    [TestMethod]
    public async Task RefusesAnUnreadableBody()
    {
        var response = await _client.PostAsync("api/subscriptions", new StringContent("{", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ConnectionLostAfterMaxioCreatedTheCustomer_IsSettledByLookup()
    {
        Maxio.Break(HttpMethod.Post, "/customers.json", FakeMaxio.Fault.LostResponse);

        await SubscribeAsync("pro", HttpStatusCode.Created);

        Assert.AreEqual(1, CustomerPosts);
        Assert.AreEqual(1, Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ConnectionLostAfterMaxioCreatedTheSubscription_IsSettledByLookup()
    {
        Maxio.Break(HttpMethod.Post, "/subscriptions.json", FakeMaxio.Fault.LostResponse);

        var created = await SubscribeAsync("pro", HttpStatusCode.Created);

        Assert.AreEqual((int)Maxio.Subscriptions.Single()["id"]!, created.Subscription!.Id);
        Assert.AreEqual(1, SubscriptionPosts);
    }

    [TestMethod]
    public async Task ConnectionLostBeforeMaxioCreatedTheCustomer_StaysPendingThenRecovers()
    {
        Maxio.Break(HttpMethod.Post, "/customers.json", FakeMaxio.Fault.LostRequest);
        await SubscribeAsync("pro", HttpStatusCode.Accepted);
        Maxio.Recover();

        await SubscribeAsync("pro", HttpStatusCode.Accepted);
        Assert.AreEqual(1, CustomerPosts);

        _host.Clock.Advance(PastAbandonment);
        await SubscribeAsync("pro", HttpStatusCode.Created);
        Assert.AreEqual(1, Maxio.Customers.Count);
    }

    [TestMethod]
    public async Task ConnectionLostBeforeMaxioCreatedTheSubscription_StaysPendingThenRecovers()
    {
        Maxio.Break(HttpMethod.Post, "/subscriptions.json", FakeMaxio.Fault.LostRequest);
        var pending = await SubscribeAsync("pro", HttpStatusCode.Accepted);
        Assert.AreEqual("processing", pending.Status);
        Assert.IsNull(pending.Subscription);
        Maxio.Recover();

        await SubscribeAsync("pro", HttpStatusCode.Accepted);
        Assert.AreEqual(1, SubscriptionPosts, "an unsettled request must not be sent again");
        CollectionAssert.AreEqual(new[] { "pro" }, (await MySubscriptionsAsync()).PendingPlanHandles);

        _host.Clock.Advance(PastAbandonment);
        await SubscribeAsync("pro", HttpStatusCode.Created);
        var mine = await MySubscriptionsAsync();
        Assert.AreEqual(1, mine.Subscriptions.Count);
        Assert.AreEqual(0, mine.PendingPlanHandles.Count);
    }

    [TestMethod]
    public async Task AnOutcomeThatCouldNotBeLookedUp_IsSettledByTheNextRead()
    {
        Maxio.Break(HttpMethod.Post, "/subscriptions.json", FakeMaxio.Fault.LostResponse);
        Maxio.Break(HttpMethod.Get, "/subscriptions/lookup.json", FakeMaxio.Fault.LostRequest);
        await SubscribeAsync("pro", HttpStatusCode.Accepted);
        Maxio.Recover();

        var mine = await MySubscriptionsAsync();

        Assert.AreEqual(1, mine.Subscriptions.Count);
        Assert.AreEqual(0, mine.PendingPlanHandles.Count);
        await SubscribeAsync("pro", HttpStatusCode.OK);
        Assert.AreEqual(1, SubscriptionPosts);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.InternalServerError)]
    [DataRow(HttpStatusCode.ServiceUnavailable)]
    public async Task AServerErrorOnAWrite_IsUnknownAndNotResent(HttpStatusCode status)
    {
        Maxio.Answer(HttpMethod.Post, "/subscriptions.json", status);

        await SubscribeAsync("pro", HttpStatusCode.Accepted);

        Assert.AreEqual(1, SubscriptionPosts);
    }

    [TestMethod]
    public async Task ARefusalIsReportedAndCanBeRetried()
    {
        Maxio.Answer(HttpMethod.Post, "/subscriptions.json", HttpStatusCode.UnprocessableEntity, """{"errors":["Product is not available."]}""");
        var refused = await SubscribeAsync("pro");
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        StringAssert.Contains(await refused.Content.ReadAsStringAsync(), "Product is not available.");
        Maxio.Recover();

        await SubscribeAsync("pro", HttpStatusCode.Created);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Unauthorized, HttpStatusCode.BadGateway)]
    [DataRow(HttpStatusCode.InternalServerError, HttpStatusCode.BadGateway)]
    [DataRow(HttpStatusCode.TooManyRequests, HttpStatusCode.ServiceUnavailable)]
    public async Task AFailedCustomerLookup_IsNotMistakenForANewCustomer(HttpStatusCode maxioStatus, HttpStatusCode expected)
    {
        Maxio.Answer(HttpMethod.Get, "/customers/lookup.json", maxioStatus, "secret detail");

        var subscribe = await SubscribeAsync("pro");
        var mine = await _client.GetAsync("api/my-subscriptions");

        Assert.AreEqual(expected, subscribe.StatusCode);
        Assert.AreEqual(expected, mine.StatusCode);
        Assert.AreEqual(0, CustomerPosts);
        var body = await subscribe.Content.ReadAsStringAsync();
        Assert.IsFalse(body.Contains("maxio", StringComparison.OrdinalIgnoreCase) || body.Contains("secret"), body);
    }

    [TestMethod]
    [DataRow(null, "https://test-site.chargify.com/site.json")]
    [DataRow("http://billing.example:8080", "http://billing.example:8080/site.json")]
    [DataRow("http://billing.example/prefix/", "http://billing.example/prefix/site.json")]
    public async Task CallsTheConfiguredAddress(string? baseUrl, string expected)
    {
        using var host = new BillingTestHost(new Dictionary<string, string?> { ["Maxio:BaseUrl"] = baseUrl });

        await host.ClientFor(host.UserName).GetAsync("api/subscription-plans");

        var request = host.Maxio.Requests.Single(r => r.Uri.AbsolutePath.EndsWith("/site.json"));
        Assert.AreEqual(expected, request.Uri.AbsoluteUri);
        Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("not-a-real-key:x")), request.Authorization);
    }

    [TestMethod]
    [DataRow("Maxio:ApiKey")]
    [DataRow("Maxio:ProductFamilyHandle")]
    public void DoesNotStartWithoutItsSettings(string key)
    {
        using var host = new BillingTestHost(new Dictionary<string, string?> { [key] = " " });

        var exception = Assert.ThrowsException<OptionsValidationException>(() => host.CreateClient());

        StringAssert.Contains(exception.Message, key);
    }

    [TestMethod]
    [DataRow("site", null, true)]
    [DataRow(null, "https://billing.example", true)]
    [DataRow(null, null, false)]
    [DataRow("site.chargify.com", null, false)]
    [DataRow("site", "billing.example", false)]
    public void ChecksTheAddressSettings(string? subdomain, string? baseUrl, bool valid)
    {
        var settings = new MaxioSettings { ApiKey = "key", ProductFamilyHandle = "family", Subdomain = subdomain, BaseUrl = baseUrl };

        Assert.AreEqual(valid, new MaxioSettingsValidator().Validate(null, settings).Succeeded);
    }
}
