using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private BillingTestHost _host = null!;

    [TestInitialize]
    public void Start() => _host = new BillingTestHost();

    [TestCleanup]
    public void Stop() => _host.Dispose();

    [TestMethod]
    public async Task EveryEndpointRequiresAToken()
    {
        _host.Client.DefaultRequestHeaders.Authorization = null;

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _host.Client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _host.Client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _host.SubscribeAsync("pro")).StatusCode);
        Assert.AreEqual(0, _host.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsOnlyOfferedPlansOfTheConfiguredFamily()
    {
        var response = await _host.Client.GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        CollectionAssert.AreEqual(new[] { "pro", "basic", "card-only" }, response!.SubscriptionPlans.Select(p => p.Handle).ToArray());
        var pro = response.SubscriptionPlans[0];
        Assert.AreEqual(299m, pro.Price);
        Assert.AreEqual("USD", pro.Currency);
        Assert.AreEqual("month", pro.IntervalUnit);
        Assert.IsTrue(response.IsComplete);
        Assert.IsTrue(response.SubscriptionPlans[2].RequiresPaymentMethod);
        // Base address used verbatim, path prefix included, and the handle comes from configuration.
        Assert.IsTrue(_host.Maxio.Requests.Any(r =>
            Uri.UnescapeDataString(r).StartsWith("GET https://maxio.invalid/base/product_families/handle:test-family/products.json")));
        Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("not-a-real-key:x")), _host.Maxio.LastAuthorization);
    }

    [TestMethod]
    public async Task SaysSoWhenThePlanListIsCutShort()
    {
        _host.Maxio.Products.AddRange(Enumerable.Range(0, 2000).Select(i => FakeMaxio.Product($"plan-{i}", 100)));

        var response = await _host.Client.GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");
        var beyondTheCap = await _host.SubscribeAsync("plan-1999");

        Assert.IsFalse(response!.IsComplete);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, beyondTheCap.StatusCode);
    }

    [TestMethod]
    public async Task SubscribesAndShowsTheSubscriptionInTheAccount()
    {
        var response = await _host.SubscribeAsync("pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var created = await ReadAsync(response);
        Assert.IsFalse(created.AlreadySubscribed);
        Assert.AreEqual("pro", created.Subscription!.PlanHandle);
        Assert.AreEqual(299m, created.Subscription.Price);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.AreEqual(new DateTimeOffset(2027, 2, 1, 0, 0, 0, TimeSpan.Zero), created.Subscription.NextBillingDate);

        var customer = _host.Maxio.CustomerWrites.Single();
        Assert.AreEqual(_host.UserName, (string?)customer["email"]);
        Assert.AreEqual("Jo", (string?)customer["first_name"]);
        var sent = _host.Maxio.SubscriptionWrites.Single();
        Assert.AreEqual("remittance", (string?)sent["payment_collection_method"]);
        Assert.AreEqual(_host.SubscriptionReference("pro"), (string?)sent["reference"]);
        Assert.AreEqual(BillingClaimState.Completed, await _host.GetClaimStateAsync(_host.SubscriptionReference("pro")));

        var mine = await ListMineAsync();
        Assert.AreEqual(created.Subscription.Id, mine.Single().Id);
        Assert.IsTrue(mine[0].IsCurrent);

        _host.SignInAs($"other-{Guid.NewGuid():N}@example.com");
        Assert.AreEqual(0, (await ListMineAsync()).Count);
    }

    [TestMethod]
    public async Task UsesInvoiceCollectionOnLegacySites()
    {
        _host.Maxio.RelationshipInvoicing = false;
        // The site is cached per host, so nothing may have read it before this.
        await _host.SubscribeAsync("pro");

        Assert.AreEqual("invoice", (string?)_host.Maxio.SubscriptionWrites.Single()["payment_collection_method"]);
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        _host.Maxio.WriteDelay = TimeSpan.FromMilliseconds(300);

        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => _host.SubscribeAsync("pro")));

        Assert.AreEqual(1, _host.Maxio.CustomerWrites.Count);
        Assert.AreEqual(1, _host.Maxio.SubscriptionWrites.Count);
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(5, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        var bodies = await Task.WhenAll(responses.Select(ReadAsync));
        Assert.AreEqual(1, bodies.Select(b => b.Subscription!.Id).Distinct().Count());
    }

    [TestMethod]
    public async Task AllowsADifferentPlanAndANewSubscriptionAfterTheOldOneEnded()
    {
        var first = (await ReadAsync(await _host.SubscribeAsync("pro"))).Subscription!;
        Assert.AreEqual(HttpStatusCode.Created, (await _host.SubscribeAsync("basic")).StatusCode);

        _host.Maxio.SetSubscriptionState(first.Id, "on_hold");
        Assert.AreEqual(HttpStatusCode.OK, (await _host.SubscribeAsync("pro")).StatusCode);

        _host.Maxio.SetSubscriptionState(first.Id, "canceled");
        Assert.AreEqual(HttpStatusCode.Created, (await _host.SubscribeAsync("pro")).StatusCode);

        Assert.AreEqual(_host.SubscriptionReference("pro", 2), (string?)_host.Maxio.SubscriptionWrites.Last()["reference"]);
        var mine = await ListMineAsync();
        Assert.AreEqual(3, mine.Count);
        Assert.IsFalse(mine.Single(s => s.Id == first.Id).IsCurrent);
        Assert.AreEqual(1, _host.Maxio.CustomerWrites.Count);
    }

    [DataTestMethod]
    [DataRow("no-such-plan", HttpStatusCode.NotFound)]
    [DataRow("retired", HttpStatusCode.NotFound)]
    [DataRow("card-only", HttpStatusCode.UnprocessableEntity)]
    [DataRow(" ", HttpStatusCode.BadRequest)]
    [DataRow(null, HttpStatusCode.BadRequest)]
    public async Task RefusesPlansThatCannotBeSubscribedToBeforeWritingAnything(string? plan, HttpStatusCode expected)
    {
        var response = await _host.SubscribeAsync(plan);

        Assert.AreEqual(expected, response.StatusCode);
        Assert.IsFalse(_host.Maxio.Requests.Any(r => r.StartsWith("POST")));
    }

    [TestMethod]
    public async Task RecoversWhenTheConnectionDropsAfterMaxioCreatedTheRecords()
    {
        _host.Maxio.After = r => r.Method == HttpMethod.Post ? throw new HttpRequestException("connection reset") : null;

        var response = await _host.SubscribeAsync("pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, _host.Maxio.CustomerWrites.Count);
        Assert.AreEqual(1, _host.Maxio.SubscriptionWrites.Count);
        Assert.AreEqual(BillingClaimState.Completed, await _host.GetClaimStateAsync(_host.SubscriptionReference("pro")));
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReportsAnUnknownOutcomeAndDoesNotResendUntilItIsSafe(bool serverError)
    {
        _host.Maxio.Before = r => !FakeMaxio.IsSubscriptionWrite(r) ? null
            : serverError ? FakeMaxio.Json(HttpStatusCode.InternalServerError, "oops")
            : throw new HttpRequestException("connection reset");
        var reference = _host.SubscriptionReference("pro");

        Assert.AreEqual(HttpStatusCode.GatewayTimeout, (await _host.SubscribeAsync("pro")).StatusCode);
        Assert.AreEqual(BillingClaimState.Unknown, await _host.GetClaimStateAsync(reference));
        Assert.AreEqual(1, SubscriptionPosts());

        // Still undecided: another attempt must not reach Maxio.
        _host.Maxio.Before = null;
        Assert.AreEqual(HttpStatusCode.Conflict, (await _host.SubscribeAsync("pro")).StatusCode);
        Assert.AreEqual(1, SubscriptionPosts());

        // The lease ran out and Maxio still does not have it: it never arrived.
        _host.Clock.Shift = BillingClaim.Lease + TimeSpan.FromSeconds(1);
        Assert.AreEqual(HttpStatusCode.Created, (await _host.SubscribeAsync("pro")).StatusCode);
        Assert.AreEqual(2, SubscriptionPosts());
        Assert.AreEqual(BillingClaimState.Completed, await _host.GetClaimStateAsync(reference));
    }

    [TestMethod]
    public async Task SettlesUnknownOutcomesInTheBackground()
    {
        // The write lands, but neither its answer nor the re-read gets through.
        _host.Maxio.After = r => FakeMaxio.IsSubscriptionWrite(r) ? throw new HttpRequestException("reset") : null;
        _host.Maxio.Before = r => r.RequestUri!.AbsolutePath.EndsWith("/subscriptions/lookup.json")
            ? FakeMaxio.Json(HttpStatusCode.BadGateway, "") : null;
        Assert.AreEqual(HttpStatusCode.GatewayTimeout, (await _host.SubscribeAsync("pro")).StatusCode);

        // This one never lands.
        _host.Maxio.After = null;
        _host.Maxio.Before = r => FakeMaxio.IsSubscriptionWrite(r) ? throw new HttpRequestException("reset") : null;
        Assert.AreEqual(HttpStatusCode.GatewayTimeout, (await _host.SubscribeAsync("basic")).StatusCode);
        _host.Maxio.Before = null;

        await _host.SettleClaimsAsync();
        Assert.AreEqual(BillingClaimState.Completed, await _host.GetClaimStateAsync(_host.SubscriptionReference("pro")));
        Assert.AreEqual(BillingClaimState.Unknown, await _host.GetClaimStateAsync(_host.SubscriptionReference("basic")));

        _host.Clock.Shift = BillingClaim.Lease + TimeSpan.FromSeconds(1);
        await _host.SettleClaimsAsync();
        Assert.IsNull(await _host.GetClaimStateAsync(_host.SubscriptionReference("basic")));
    }

    [TestMethod]
    public async Task PassesOnWhyMaxioRefusedAndAllowsAnotherAttempt()
    {
        _host.Maxio.Before = r => FakeMaxio.IsSubscriptionWrite(r)
            ? FakeMaxio.Json(HttpStatusCode.UnprocessableEntity, """{"errors":["Plan is not available."]}""") : null;

        var refused = await _host.SubscribeAsync("pro");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        StringAssert.Contains(await refused.Content.ReadAsStringAsync(), "Plan is not available.");
        Assert.IsNull(await _host.GetClaimStateAsync(_host.SubscriptionReference("pro")));

        _host.Maxio.Before = null;
        Assert.AreEqual(HttpStatusCode.Created, (await _host.SubscribeAsync("pro")).StatusCode);
    }

    [TestMethod]
    public async Task AdoptsACustomerThatAppearedElsewhere()
    {
        // Another deployment creates the customer between our look-up and our write.
        var lookups = 0;
        _host.Maxio.Before = r => r.RequestUri!.AbsolutePath.EndsWith("/customers/lookup.json") && ++lookups == 2
            ? FakeMaxio.Json(HttpStatusCode.NotFound, "{}") : null;
        await _host.SubscribeAsync("basic");
        _host.Clock.Shift = BillingClaim.Lease + TimeSpan.FromSeconds(1);

        Assert.AreEqual(HttpStatusCode.Created, (await _host.SubscribeAsync("pro")).StatusCode);
        Assert.AreEqual(2, _host.Maxio.CustomerWrites.Count); // the second was refused by Maxio
        Assert.AreEqual(2, (await ListMineAsync()).Count);
    }

    [DataTestMethod]
    [DataRow(HttpStatusCode.Unauthorized, HttpStatusCode.BadGateway)]
    [DataRow(HttpStatusCode.InternalServerError, HttpStatusCode.ServiceUnavailable)]
    [DataRow(HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable)] // a body that is not what was promised
    public async Task NeverMistakesAFailedReadForNoSubscriptions(HttpStatusCode maxio, HttpStatusCode expected)
    {
        _host.Maxio.Before = _ => FakeMaxio.Json(maxio, """{"customer":"secret detail"}""");

        var response = await _host.Client.GetAsync("api/my-subscriptions");

        Assert.AreEqual(expected, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.IsFalse(body.Contains("maxio", StringComparison.OrdinalIgnoreCase) || body.Contains("secret"), body);
    }

    private int SubscriptionPosts() =>
        _host.Maxio.Requests.Count(r => r.StartsWith("POST") && r.EndsWith("/subscriptions.json"));

    private static async Task<CreateSubscriptionResponse> ReadAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!;

    private async Task<List<SubscriptionDto>> ListMineAsync() =>
        (await _host.Client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions"))!.Subscriptions;
}
