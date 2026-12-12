using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static StringContent SubscribeBody(string planHandle) =>
        new(JsonSerializer.Serialize(new { planHandle }), Encoding.UTF8, "application/json");

    private static async Task<T> Read<T>(HttpResponseMessage response) =>
        (await response.Content.ReadAsStringAsync()).FromJson<T>()!;

    // ------------------------------------------------------------------ auth

    [TestMethod]
    public async Task EndpointsRequireAJwt()
    {
        using var app = new MaxioTestApplication();
        var anonymous = app.CreateClient();

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.PostAsync("api/subscriptions", SubscribeBody("pro-plan"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.IsTrue(app.Maxio.Requests.IsEmpty);
    }

    // ------------------------------------------------------------------ plans

    [TestMethod]
    public async Task ListsNonArchivedPlansOfTheConfiguredFamily()
    {
        using var app = new MaxioTestApplication();
        var (client, _) = await app.NewShopperAsync();

        var response = await client.GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var model = await Read<ListSubscriptionPlansResponse>(response);
        CollectionAssert.AreEquivalent(new[] { "basic-plan", "pro-plan" }, model.Plans.Select(p => p.Handle).ToArray());
        var pro = model.Plans.Single(p => p.Handle == "pro-plan");
        Assert.AreEqual(29900, pro.PriceInCents);
        Assert.AreEqual(299.00m, pro.Price);
        Assert.AreEqual("month", pro.IntervalUnit);
        Assert.IsFalse(model.Truncated);

        // The family is addressed by the configured handle on the configured base URL, with Basic auth.
        var sent = app.Maxio.Requests.Single();
        Assert.AreEqual(FakeMaxio.Host, sent.RequestUri!.Host);
        StringAssert.Contains(Uri.UnescapeDataString(sent.RequestUri.AbsolutePath), $"/product_families/handle:{FakeMaxio.FamilyHandle}/products.json");
        StringAssert.Contains(sent.RequestUri.Query, "per_page=200");
    }

    [TestMethod]
    public async Task PlanListReportsTruncationAtThePageCap()
    {
        using var app = new MaxioTestApplication();
        app.Maxio.EndlessProductPages = true;
        var (client, _) = await app.NewShopperAsync();

        var model = await Read<ListSubscriptionPlansResponse>(await client.GetAsync("api/subscription-plans"));

        Assert.IsTrue(model.Truncated);
        Assert.AreEqual(SubscriptionPlanCatalog.MaxPages, app.Maxio.Count(HttpMethod.Get, "/products.json"));
    }

    [TestMethod]
    public async Task MisconfiguredFamilyIsReportedAsUnavailableNotAsTheCallersFault()
    {
        using var app = new MaxioTestApplication();
        app.Settings["Maxio:ProductFamilyHandle"] = "no-such-family";
        var (client, _) = await app.NewShopperAsync();

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.IsFalse(body.Contains("maxio.test"), "SDK details (URLs) must not reach the caller");
    }

    // ------------------------------------------------------------------ subscribe (hero flow)

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndSubscriptionAndShowsItInMySubscriptions()
    {
        using var app = new MaxioTestApplication();
        var (client, userName) = await app.NewShopperAsync();

        var response = await client.PostAsync("api/subscriptions", SubscribeBody("pro-plan"));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var created = await Read<CreateSubscriptionResponse>(response);
        Assert.AreEqual("created", created.Status);
        Assert.AreEqual("pro-plan", created.Subscription!.PlanHandle);
        Assert.AreEqual("Pro", created.Subscription.PlanName);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.AreEqual(29900, created.Subscription.PriceInCents);
        Assert.IsNotNull(created.Subscription.NextBillingAt);

        // The customer carries the deterministic reference; the subscription carries our reference.
        var reference = SubscriptionService.CustomerReferenceFor(userName);
        Assert.IsTrue(app.Maxio.CustomersByReference.ContainsKey(reference));
        Assert.AreEqual(userName, (string)app.Maxio.CustomersByReference[reference]["email"]!);
        Assert.AreEqual(created.SubscriptionReference, (string)app.Maxio.Subscriptions.Values.Single()["reference"]!);

        // No card is captured, so the subscription is invoiced: remittance on a Relationship Invoicing site.
        Assert.AreEqual("remittance", app.Maxio.LastCollectionMethod);

        var mine = await Read<ListMySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(created.Subscription.Id, mine.Subscriptions.Single().Id);
        Assert.AreEqual(0, mine.PendingConfirmations);
    }

    [TestMethod]
    public async Task StatementsArchitectureSiteIsInvoicedAndTheSiteReadIsCached()
    {
        using var app = new MaxioTestApplication();
        app.Maxio.RelationshipInvoicing = false;
        var (client, _) = await app.NewShopperAsync();

        Assert.AreEqual(HttpStatusCode.Created, (await client.PostAsync("api/subscriptions", SubscribeBody("pro-plan"))).StatusCode);
        Assert.AreEqual("invoice", app.Maxio.LastCollectionMethod);
        Assert.AreEqual(HttpStatusCode.Created, (await client.PostAsync("api/subscriptions", SubscribeBody("basic-plan"))).StatusCode);
        Assert.AreEqual(1, app.Maxio.ReadSiteCalls);
    }

    [TestMethod]
    public async Task MySubscriptionsIsEmptyForAShopperWithNoBillingAccount()
    {
        using var app = new MaxioTestApplication();
        var (client, _) = await app.NewShopperAsync();

        var mine = await Read<ListMySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"));

        Assert.AreEqual(0, mine.Subscriptions.Count);
        Assert.AreEqual(0, app.Maxio.CreateCustomerCalls, "reading must never create a customer");
    }

    [TestMethod]
    public async Task UnknownOrArchivedPlanIsRejectedWithoutAnyMaxioWrite()
    {
        using var app = new MaxioTestApplication();
        var (client, _) = await app.NewShopperAsync();

        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsync("api/subscriptions", SubscribeBody("not-a-plan"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsync("api/subscriptions", SubscribeBody("legacy-plan"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsync("api/subscriptions", SubscribeBody(""))).StatusCode);
        Assert.AreEqual(0, app.Maxio.CreateCustomerCalls);
        Assert.AreEqual(0, app.Maxio.CreateSubscriptionCalls);
    }

    // ------------------------------------------------------------------ duplicates

    [TestMethod]
    public async Task RepeatedSubscribeReturnsTheExistingSubscriptionInsteadOfCreatingAnother()
    {
        using var app = new MaxioTestApplication();
        var (client, _) = await app.NewShopperAsync();

        var first = await Read<CreateSubscriptionResponse>(await client.PostAsync("api/subscriptions", SubscribeBody("pro-plan")));
        var secondResponse = await client.PostAsync("api/subscriptions", SubscribeBody("pro-plan"));

        Assert.AreEqual(HttpStatusCode.OK, secondResponse.StatusCode);
        var second = await Read<CreateSubscriptionResponse>(secondResponse);
        Assert.AreEqual("existing", second.Status);
        Assert.AreEqual(first.Subscription!.Id, second.Subscription!.Id);
        Assert.AreEqual(1, app.Maxio.CreateCustomerCalls);
        Assert.AreEqual(1, app.Maxio.CreateSubscriptionCalls);
    }

    [TestMethod]
    public async Task ConcurrentDoubleClickCreatesExactlyOneCustomerAndOneSubscription()
    {
        using var app = new MaxioTestApplication();
        app.Maxio.CreateSubscriptionDelay = TimeSpan.FromMilliseconds(400);
        var (client, _) = await app.NewShopperAsync();

        var responses = await Task.WhenAll(Enumerable.Range(0, 6)
            .Select(_ => client.PostAsync("api/subscriptions", SubscribeBody("pro-plan"))));

        Assert.AreEqual(1, app.Maxio.CreateCustomerCalls, "one customer");
        Assert.AreEqual(1, app.Maxio.CreateSubscriptionCalls, "one subscription");
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.IsTrue(responses.All(r => r.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK or HttpStatusCode.Conflict),
            string.Join(",", responses.Select(r => (int)r.StatusCode)));
    }

    [TestMethod]
    public async Task SubscriptionThatAlreadyExistsAtMaxioIsReusedAfterLocalStateIsLost()
    {
        using var app = new MaxioTestApplication();
        var (client, userName) = await app.NewShopperAsync();
        // Maxio already holds customer + subscription (e.g. the in-memory database was reset by a restart).
        var customer = app.Maxio.SeedCustomer(SubscriptionService.CustomerReferenceFor(userName));
        var existing = app.Maxio.SeedSubscription((int)customer["id"]!, "pro-plan", "eshop-sub-earlier");

        var response = await client.PostAsync("api/subscriptions", SubscribeBody("pro-plan"));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var model = await Read<CreateSubscriptionResponse>(response);
        Assert.AreEqual((int)existing["id"]!, model.Subscription!.Id);
        Assert.AreEqual(0, app.Maxio.CreateCustomerCalls);
        Assert.AreEqual(0, app.Maxio.CreateSubscriptionCalls);
    }

    [TestMethod]
    public async Task ADifferentPlanCanStillBeSubscribed()
    {
        using var app = new MaxioTestApplication();
        var (client, _) = await app.NewShopperAsync();

        Assert.AreEqual(HttpStatusCode.Created, (await client.PostAsync("api/subscriptions", SubscribeBody("pro-plan"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Created, (await client.PostAsync("api/subscriptions", SubscribeBody("basic-plan"))).StatusCode);

        var mine = await Read<ListMySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(2, mine.Subscriptions.Count);
        Assert.AreEqual(1, app.Maxio.CreateCustomerCalls);
    }

    // ------------------------------------------------------------------ provider refusals

    [TestMethod]
    public async Task MaxioValidationErrorIsReturnedAs422AndTheClaimIsReleased()
    {
        using var app = new MaxioTestApplication();
        app.Maxio.RejectSubscriptionWith = "A payment profile is required.";
        var (client, _) = await app.NewShopperAsync();

        var rejected = await client.PostAsync("api/subscriptions", SubscribeBody("pro-plan"));

        Assert.AreEqual((HttpStatusCode)422, rejected.StatusCode);
        StringAssert.Contains(await rejected.Content.ReadAsStringAsync(), "A payment profile is required.");

        // Nothing was created, so the shopper can try again once the cause is fixed.
        app.Maxio.RejectSubscriptionWith = null;
        Assert.AreEqual(HttpStatusCode.Created, (await client.PostAsync("api/subscriptions", SubscribeBody("pro-plan"))).StatusCode);
        Assert.AreEqual(2, app.Maxio.CreateSubscriptionCalls);
    }

    // ------------------------------------------------------------------ unknown outcomes

    [TestMethod]
    public async Task ConnectionDroppedAfterMaxioCreatedTheSubscriptionIsSettledAsCreated()
    {
        using var app = new MaxioTestApplication();
        app.Maxio.DropConnectionAfterCreatingSubscription = true;
        var (client, _) = await app.NewShopperAsync();

        var response = await client.PostAsync("api/subscriptions", SubscribeBody("pro-plan"));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = await Read<CreateSubscriptionResponse>(response);
        Assert.AreEqual((int)app.Maxio.Subscriptions.Values.Single()["id"]!, model.Subscription!.Id);
        Assert.AreEqual(1, app.Maxio.CreateSubscriptionCalls, "a POST must never be re-sent");
        Assert.AreEqual(1, app.Maxio.Count(HttpMethod.Get, "/subscriptions/lookup.json"), "settled by reference");

        // And a repeat is recognised as the same subscription.
        app.Maxio.DropConnectionAfterCreatingSubscription = false;
        Assert.AreEqual(HttpStatusCode.OK, (await client.PostAsync("api/subscriptions", SubscribeBody("pro-plan"))).StatusCode);
        Assert.AreEqual(1, app.Maxio.CreateSubscriptionCalls);
    }

    [TestMethod]
    public async Task ConnectionFailureBeforeMaxioActedIsReportedAndCanBeRetried()
    {
        using var app = new MaxioTestApplication();
        app.Maxio.DropConnectionBeforeCreatingSubscription = true;
        var (client, _) = await app.NewShopperAsync();

        var failed = await client.PostAsync("api/subscriptions", SubscribeBody("pro-plan"));

        Assert.AreEqual(HttpStatusCode.BadGateway, failed.StatusCode);
        Assert.AreEqual(1, app.Maxio.CreateSubscriptionCalls);
        Assert.AreEqual(1, app.Maxio.Count(HttpMethod.Get, "/subscriptions/lookup.json"), "settled (as not created) before answering");

        app.Maxio.DropConnectionBeforeCreatingSubscription = false;
        Assert.AreEqual(HttpStatusCode.Created, (await client.PostAsync("api/subscriptions", SubscribeBody("pro-plan"))).StatusCode);
    }

    [TestMethod]
    public async Task UnsettledOutcomeIsReportedPendingAndSettledByMySubscriptions()
    {
        using var app = new MaxioTestApplication();
        app.Maxio.DropConnectionAfterCreatingSubscription = true;
        app.Maxio.FailSubscriptionReadsAfterCreate = true;
        var (client, _) = await app.NewShopperAsync();

        var response = await client.PostAsync("api/subscriptions", SubscribeBody("pro-plan"));

        // The create landed but neither the answer nor the settling read came back: pending, not failed.
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode);
        Assert.AreEqual("pending", (await Read<CreateSubscriptionResponse>(response)).Status);

        // A retry while still unknown must not create a second subscription.
        var retry = await client.PostAsync("api/subscriptions", SubscribeBody("pro-plan"));
        Assert.AreEqual(HttpStatusCode.Accepted, retry.StatusCode);
        Assert.AreEqual(1, app.Maxio.CreateSubscriptionCalls);

        // Maxio becomes readable again: my-subscriptions settles the claim and shows the subscription.
        app.Maxio.DropConnectionAfterCreatingSubscription = false;
        app.Maxio.FailSubscriptionReadsAfterCreate = false;
        app.Maxio.FailSubscriptionReads = false;
        var mine = await Read<ListMySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(0, mine.PendingConfirmations);
        Assert.AreEqual("pro-plan", mine.Subscriptions.Single().PlanHandle);

        Assert.AreEqual(HttpStatusCode.OK, (await client.PostAsync("api/subscriptions", SubscribeBody("pro-plan"))).StatusCode);
        Assert.AreEqual(1, app.Maxio.CreateSubscriptionCalls);
    }

    [TestMethod]
    public async Task ConnectionDroppedAfterMaxioCreatedTheCustomerIsSettledByReference()
    {
        using var app = new MaxioTestApplication();
        app.Maxio.DropConnectionAfterCreatingCustomer = true;
        var (client, _) = await app.NewShopperAsync();

        var response = await client.PostAsync("api/subscriptions", SubscribeBody("pro-plan"));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, app.Maxio.CreateCustomerCalls, "a POST must never be re-sent");
        Assert.AreEqual(1, app.Maxio.CustomersByReference.Count);
        Assert.AreEqual(1, app.Maxio.CreateSubscriptionCalls);
    }
}
