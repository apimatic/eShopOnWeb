using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private const string CustomersPath = "/customers.json";
    private const string SubscriptionsPath = "/subscriptions.json";

    private SubscriptionApplication _app = null!;
    private string _user = null!;

    [TestInitialize]
    public void Initialize()
    {
        _app = new SubscriptionApplication();
        _user = NewUser(); // The in-memory database is shared by all hosts in this process.
    }

    [TestCleanup]
    public void Cleanup() => _app.Dispose();

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("GET", "api/my-subscriptions")]
    public async Task RefusesAnonymousCallers(string method, string route)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), route);
        if (method == "POST") request.Content = JsonContent.Create(new { planHandle = "gold" });

        var response = await _app.ClientFor(null).SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, _app.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsThePlansOfTheConfiguredFamily()
    {
        var model = await _app.ClientFor(_user).GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        CollectionAssert.AreEqual(new[] { "gold", "silver" }, model!.SubscriptionPlans.Select(p => p.Handle).ToArray());
        var gold = model.SubscriptionPlans[0];
        Assert.AreEqual(49.99m, gold.Price);
        Assert.AreEqual("USD", gold.Currency);
        Assert.AreEqual("month", gold.IntervalUnit);
        Assert.IsFalse(model.IsTruncated);

        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes("not-a-real-key:x"));
        Assert.AreEqual($"Basic {credentials}", _app.Maxio.Requests[0].Authorization);
    }

    [TestMethod]
    public async Task SubscribesAndShowsTheSubscriptionInTheAccount()
    {
        var response = await SubscribeAsync("gold");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>();
        Assert.AreEqual("Created", model!.Result);
        Assert.AreEqual("gold plan", model.Subscription!.PlanName);
        Assert.AreEqual(49.99m, model.Subscription.Price);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.AreEqual(new DateTimeOffset(2030, 2, 1, 0, 0, 0, TimeSpan.Zero), model.Subscription.NextBillingDate);

        var mine = await ListMineAsync();
        Assert.AreEqual(model.Subscription.Id, mine.Subscriptions.Single().Id);

        var sent = _app.Maxio.Requests.Single(r => r.Method == "POST" && r.Path == SubscriptionsPath).Body!;
        StringAssert.Contains(sent, "\"payment_collection_method\":\"remittance\"");
        Assert.AreEqual(BillingClaimStatus.Completed, (await _app.FindClaimAsync(Reference("gold", 1)))!.Status);
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        var responses = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => SubscribeAsync("gold")));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(11, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _app.Maxio.Posts(CustomersPath));
        Assert.AreEqual(1, _app.Maxio.Posts(SubscriptionsPath));
    }

    [TestMethod]
    public async Task ConcurrentRequestsForDifferentPlansShareOneCustomer()
    {
        var responses = await Task.WhenAll(SubscribeAsync("gold"), SubscribeAsync("silver"));

        Assert.IsTrue(responses.All(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(1, _app.Maxio.Posts(CustomersPath));
        Assert.AreEqual(2, (await ListMineAsync()).Subscriptions.Count);
    }

    [TestMethod]
    public async Task RecognisesTheSubscriptionAfterLosingLocalRecords()
    {
        await SubscribeAsync("gold");
        await _app.LoseLocalRecordsAsync();

        var response = await SubscribeAsync("gold");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(1, _app.Maxio.Posts(CustomersPath));
        Assert.AreEqual(1, _app.Maxio.Posts(SubscriptionsPath));
    }

    [TestMethod]
    public async Task AllowsSubscribingAgainAfterTheSubscriptionEnded()
    {
        await SubscribeAsync("gold");
        _app.Maxio.Subscriptions.Single().State = "canceled";

        var response = await SubscribeAsync("gold");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(Reference("gold", 2), _app.Maxio.Subscriptions[1].Reference);
        var ended = (await ListMineAsync()).Subscriptions.Single(s => s.State == "canceled");
        Assert.IsNull(ended.NextBillingDate);
    }

    [TestMethod]
    [DataRow("on_hold")]
    [DataRow("past_due")]
    [DataRow("a_state_from_the_future")]
    public async Task TreatsAnyOtherStateAsStillSubscribed(string state)
    {
        await SubscribeAsync("gold");
        _app.Maxio.Subscriptions.Single().State = state;

        var response = await SubscribeAsync("gold");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(1, _app.Maxio.Posts(SubscriptionsPath));
    }

    [TestMethod]
    [DataRow("{\"planHandle\":\"platinum\"}")]
    [DataRow("{\"planHandle\":\" \"}")]
    [DataRow("{}")]
    [DataRow("{not json")]
    public async Task RefusesAPlanThatIsNotOfferedBeforeWritingAnything(string body)
    {
        var response = await _app.ClientFor(_user)
            .PostAsync("api/subscriptions", new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.IsFalse(_app.Maxio.Requests.Any(r => r.Method == "POST"));
    }

    [TestMethod]
    [DataRow(CustomersPath)]
    [DataRow(SubscriptionsPath)]
    public async Task SettlesACreateWhoseAnswerWasLost(string path)
    {
        _app.Maxio.After = r => { if (IsPost(r, path)) throw new HttpRequestException("connection reset"); };

        var response = await SubscribeAsync("gold");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, _app.Maxio.Posts(path));
        Assert.AreEqual(1, _app.Maxio.Subscriptions.Count);
        Assert.AreEqual(BillingClaimStatus.Completed, (await _app.FindClaimAsync(Reference("gold", 1)))!.Status);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow(HttpStatusCode.InternalServerError)]
    [DataRow(HttpStatusCode.ServiceUnavailable)]
    public async Task AnswersPendingAndNeverResendsWhileTheOutcomeIsUnknown(HttpStatusCode? status)
    {
        _app.Maxio.Before = r => !IsPost(r, SubscriptionsPath) ? null
            : status is null ? throw new HttpRequestException("connection reset") : new HttpResponseMessage(status.Value);

        var first = await SubscribeAsync("gold");
        var second = await SubscribeAsync("gold");

        Assert.AreEqual(HttpStatusCode.Accepted, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.Accepted, second.StatusCode);
        Assert.AreEqual("Pending", (await first.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!.Result);
        Assert.AreEqual(1, _app.Maxio.Posts(SubscriptionsPath));
        Assert.AreEqual(BillingClaimStatus.Unknown, (await _app.FindClaimAsync(Reference("gold", 1)))!.Status);
    }

    [TestMethod]
    public async Task RelaysARefusalAndLetsTheShopperTryAgain()
    {
        _app.Maxio.Before = r => IsPost(r, SubscriptionsPath)
            ? FakeMaxio.Json(HttpStatusCode.UnprocessableEntity, new { errors = new[] { "A payment method is required." } })
            : null;

        var refused = await SubscribeAsync("gold");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        StringAssert.Contains(await refused.Content.ReadAsStringAsync(), "A payment method is required.");
        Assert.IsNull(await _app.FindClaimAsync(Reference("gold", 1)));

        _app.Maxio.Before = null;
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync("gold")).StatusCode);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Unauthorized, HttpStatusCode.BadGateway)]
    [DataRow(HttpStatusCode.NotFound, HttpStatusCode.BadGateway)]
    [DataRow(HttpStatusCode.TooManyRequests, HttpStatusCode.ServiceUnavailable)]
    public async Task DoesNotBlameTheCallerForProviderTrouble(HttpStatusCode provider, HttpStatusCode expected)
    {
        _app.Maxio.Before = _ => new HttpResponseMessage(provider) { Content = new StringContent("secret detail") };

        var response = await _app.ClientFor(_user).GetAsync("api/subscription-plans");

        Assert.AreEqual(expected, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.IsFalse(body.Contains("maxio", StringComparison.OrdinalIgnoreCase) || body.Contains("secret"), body);
    }

    [TestMethod]
    public async Task ReportsAProviderFailureRatherThanAnEmptyAccount()
    {
        _app.Maxio.Before = _ => new HttpResponseMessage(HttpStatusCode.Forbidden);

        var response = await _app.ClientFor(_user).GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
    }

    [TestMethod]
    public async Task ShowsShoppersOnlyTheirOwnSubscriptions()
    {
        await SubscribeAsync("gold");

        var other = await _app.ClientFor(NewUser()).GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");

        Assert.AreEqual(0, other!.Subscriptions.Count);
    }

    private Task<HttpResponseMessage> SubscribeAsync(string plan) =>
        _app.ClientFor(_user).PostAsJsonAsync("api/subscriptions", new { planHandle = plan });

    private async Task<ListMySubscriptionsResponse> ListMineAsync() =>
        (await _app.ClientFor(_user).GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions"))!;

    private string Reference(string plan, int attempt) =>
        BillingReferences.ForSubscription(BillingReferences.ForCustomer(_user), plan, attempt);

    private static bool IsPost(HttpRequestMessage request, string path) =>
        request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == path;

    private static string NewUser() => $"{Guid.NewGuid():N}@example.com";
}
