using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private const string Customers = "/customers.json";
    private const string Subscriptions = "/subscriptions.json";

    [TestMethod]
    public async Task EndpointsRequireAJwt()
    {
        await using var host = await SubscriptionTestHost.StartAsync();
        var anonymous = host.AnonymousClient();

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.PostAsync("api/subscriptions", new StringContent("{\"planHandle\":\"eshop-pro\"}", System.Text.Encoding.UTF8, "application/json"))).StatusCode);
        Assert.AreEqual(0, host.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsTheConfiguredFamilysPlans_SkippingArchived()
    {
        var maxio = new FakeMaxio();
        maxio.Products.Add(FakeMaxio.Product(3, "old-plan", "Old Plan", 100, archived: true));
        await using var host = await SubscriptionTestHost.StartAsync(maxio);

        var response = await host.Client.GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>()!;
        CollectionAssert.AreEquivalent(new[] { "eshop-pro", "basic-plan" }, model.Plans.Select(p => p.Handle).ToArray());
        var pro = model.Plans.Single(p => p.Handle == "eshop-pro");
        Assert.AreEqual(29900, pro.PriceInCents);
        Assert.AreEqual(299m, pro.Price);
        Assert.AreEqual("month", pro.IntervalUnit);
        Assert.IsTrue(model.IsComplete);

        // Maxio:BaseUrl is used verbatim, and the family is addressed by handle.
        var request = maxio.Requests.Single();
        Assert.AreEqual("maxio-stub.test.invalid", request.Uri.Host);
        StringAssert.Contains(request.Uri.AbsolutePath, "handle%3Atest-family");
    }

    [TestMethod]
    public async Task Subscribe_CreatesCustomerAndSubscription_AndConfirmsPlanPriceStateAndNextBilling()
    {
        await using var host = await SubscriptionTestHost.StartAsync();

        var response = await host.SubscribeAsync("eshop-pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        Assert.AreEqual("created", model.Status);
        Assert.AreEqual("eshop-pro", model.Subscription.PlanHandle);
        Assert.AreEqual("Pro Plan", model.Subscription.PlanName);
        Assert.AreEqual(299m, model.Subscription.Price);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.AreEqual(DateTimeOffset.Parse("2027-01-12T10:00:00-05:00"), model.Subscription.NextBillingAt);
        Assert.IsNotNull(model.Subscription.Id);

        // Customer: looked up by reference first, then created with that reference.
        var customer = host.Maxio.SentBodies(HttpMethod.Post, Customers).Single()["customer"]!;
        StringAssert.StartsWith((string)customer["reference"]!, "eshop-user-");
        Assert.AreEqual(host.UserName, (string)customer["email"]!);
        Assert.AreEqual(1, host.Maxio.Count(HttpMethod.Get, "/customers/lookup.json"));

        // Subscription: plan by handle, the stored customer id, our reference, and invoice collection (no card).
        var subscription = host.Maxio.SentBodies(HttpMethod.Post, Subscriptions).Single()["subscription"]!;
        Assert.AreEqual("eshop-pro", (string)subscription["product_handle"]!);
        Assert.AreEqual("remittance", (string)subscription["payment_collection_method"]!);
        Assert.AreEqual(model.Subscription.Reference, (string)subscription["reference"]!);
        Assert.IsNotNull(subscription["customer_id"]);
    }

    [TestMethod]
    public async Task Subscribe_OnAStatementsSite_UsesInvoiceCollection()
    {
        await using var host = await SubscriptionTestHost.StartAsync(new FakeMaxio { RelationshipInvoicing = false });

        (await host.SubscribeAsync("basic-plan")).EnsureSuccessStatusCode();

        var subscription = host.Maxio.SentBodies(HttpMethod.Post, Subscriptions).Single()["subscription"]!;
        Assert.AreEqual("invoice", (string)subscription["payment_collection_method"]!);
    }

    [TestMethod]
    public async Task Subscribe_DoubleSubmit_ReachesMaxioOnlyOnce()
    {
        var maxio = new FakeMaxio { CreateSubscriptionDelay = TimeSpan.FromMilliseconds(750) };
        await using var host = await SubscriptionTestHost.StartAsync(maxio);
        // Warm the plan and site caches so both requests race on the claim itself.
        (await host.Client.GetAsync("api/subscription-plans")).EnsureSuccessStatusCode();

        var responses = await Task.WhenAll(host.SubscribeAsync("eshop-pro"), host.SubscribeAsync("eshop-pro"));

        var statuses = responses.Select(r => r.StatusCode).OrderBy(s => (int)s).ToArray();
        CollectionAssert.AreEqual(new[] { HttpStatusCode.Created, HttpStatusCode.Conflict }, statuses);
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, Customers));
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, Subscriptions));

        // A later repeat is answered from the claim: no new customer, no new subscription.
        var repeat = await host.SubscribeAsync("eshop-pro");
        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
        Assert.AreEqual("already_subscribed", (await repeat.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!.Status);
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, Customers));
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, Subscriptions));
    }

    [TestMethod]
    public async Task Subscribe_ToASecondPlan_ReusesTheCustomer()
    {
        await using var host = await SubscriptionTestHost.StartAsync();

        Assert.AreEqual(HttpStatusCode.Created, (await host.SubscribeAsync("eshop-pro")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Created, (await host.SubscribeAsync("basic-plan")).StatusCode);

        Assert.AreEqual(1, host.Maxio.Count(HttpMethod.Post, Customers));
        Assert.AreEqual(2, host.Maxio.Count(HttpMethod.Post, Subscriptions));
    }

    [TestMethod]
    public async Task Subscribe_UnknownOrMissingPlan_Returns400_AndWritesNothing()
    {
        await using var host = await SubscriptionTestHost.StartAsync();

        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.SubscribeAsync("not-a-plan")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.SubscribeAsync(null)).StatusCode);

        Assert.AreEqual(0, host.Maxio.Count(HttpMethod.Post, Customers));
        Assert.AreEqual(0, host.Maxio.Count(HttpMethod.Post, Subscriptions));
    }

    [TestMethod]
    public async Task Subscribe_RejectedByMaxio_Returns422WithItsMessage_AndReleasesTheClaim()
    {
        var maxio = new FakeMaxio();
        maxio.CreateSubscriptionBehaviors.Enqueue(CreateSubscriptionBehavior.Reject422);
        await using var host = await SubscriptionTestHost.StartAsync(maxio);

        var rejected = await host.SubscribeAsync("eshop-pro");

        Assert.AreEqual((HttpStatusCode)422, rejected.StatusCode);
        StringAssert.Contains(await rejected.Content.ReadAsStringAsync(), "No payment method was on file");

        // The claim was released, so the user can try again.
        Assert.AreEqual(HttpStatusCode.Created, (await host.SubscribeAsync("eshop-pro")).StatusCode);
        Assert.AreEqual(2, maxio.Count(HttpMethod.Post, Subscriptions));
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, Customers));
    }

    [TestMethod]
    public async Task Subscribe_ConnectionDropsAfterMaxioApplied_SettlesByReference_Returns201()
    {
        var maxio = new FakeMaxio();
        maxio.CreateSubscriptionBehaviors.Enqueue(CreateSubscriptionBehavior.ApplyThenDropConnection);
        await using var host = await SubscriptionTestHost.StartAsync(maxio);

        var response = await host.SubscribeAsync("eshop-pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        Assert.AreEqual("active", model.Subscription.State);
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, Subscriptions), "the write must not be re-sent");
        Assert.AreEqual(1, maxio.Count(HttpMethod.Get, "/subscriptions/lookup.json"), "the outcome is settled by reference");

        // Recorded as completed: a repeat does not create a second subscription.
        Assert.AreEqual(HttpStatusCode.OK, (await host.SubscribeAsync("eshop-pro")).StatusCode);
        Assert.AreEqual(1, maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task Subscribe_CustomerCreateConnectionDropsAfterMaxioApplied_SettlesByReference_AndCreatesNoSecondCustomer()
    {
        var maxio = new FakeMaxio { DropConnectionAfterNextCustomerCreate = true };
        await using var host = await SubscriptionTestHost.StartAsync(maxio);

        var response = await host.SubscribeAsync("eshop-pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, Customers), "the customer write must not be re-sent");
        Assert.AreEqual(2, maxio.Count(HttpMethod.Get, "/customers/lookup.json"), "looked up before the create, and again to settle it");
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, Subscriptions));
    }

    [TestMethod]
    public async Task Subscribe_ConnectionDropsAndOutcomeUnconfirmed_Returns202_ThenMySubscriptionsSettlesIt()
    {
        var maxio = new FakeMaxio();
        maxio.CreateSubscriptionBehaviors.Enqueue(CreateSubscriptionBehavior.DropConnectionWithoutApplying);
        await using var host = await SubscriptionTestHost.StartAsync(maxio);

        var response = await host.SubscribeAsync("eshop-pro");

        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode);
        var pending = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        Assert.AreEqual("pending_confirmation", pending.Status);

        var mine = (await (await host.Client.GetAsync("api/my-subscriptions")).Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>()!;
        Assert.AreEqual(0, mine.Subscriptions.Count);
        Assert.AreEqual(pending.Subscription.Reference, mine.Pending.Single().Reference);

        // Retrying re-reads Maxio by the same reference, then re-sends under that reference.
        var retry = await host.SubscribeAsync("eshop-pro");
        Assert.AreEqual(HttpStatusCode.Created, retry.StatusCode);
        var created = (await retry.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        Assert.AreEqual(pending.Subscription.Reference, created.Subscription.Reference);
        Assert.AreEqual(1, maxio.SubscriptionCount);

        mine = (await (await host.Client.GetAsync("api/my-subscriptions")).Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>()!;
        Assert.AreEqual(1, mine.Subscriptions.Count);
        Assert.AreEqual(0, mine.Pending.Count);
    }

    [TestMethod]
    public async Task MySubscriptions_SettlesAnUnknownClaimThatMaxioDidApply()
    {
        var maxio = new FakeMaxio();
        maxio.CreateSubscriptionBehaviors.Enqueue(CreateSubscriptionBehavior.ApplyThenDropConnection);
        // The in-request re-read (lookup, then the customer's list) fails too, so the outcome stays unknown.
        maxio.FailNextSubscriptionReads = 2;
        await using var host = await SubscriptionTestHost.StartAsync(maxio);

        Assert.AreEqual(HttpStatusCode.Accepted, (await host.SubscribeAsync("eshop-pro")).StatusCode);

        var mine = (await (await host.Client.GetAsync("api/my-subscriptions")).Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>()!;
        var subscription = mine.Subscriptions.Single();
        Assert.AreEqual("eshop-pro", subscription.PlanHandle);
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(299m, subscription.Price);
        Assert.IsNotNull(subscription.NextBillingAt);
        Assert.AreEqual(0, mine.Pending.Count, "the unknown claim was settled by reference");

        // Settled as completed: subscribing again creates nothing.
        Assert.AreEqual(HttpStatusCode.OK, (await host.SubscribeAsync("eshop-pro")).StatusCode);
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, Subscriptions));
    }

    [TestMethod]
    public async Task MySubscriptions_WithoutABillingAccount_IsEmpty_AndCallsNoMaxioOperation()
    {
        await using var host = await SubscriptionTestHost.StartAsync();

        var response = await host.Client.GetAsync("api/my-subscriptions");

        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>()!;
        Assert.AreEqual(0, model.Subscriptions.Count);
        Assert.AreEqual(0, host.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task Subscribe_AfterTheSubscriptionWasCanceled_CreatesANewOne()
    {
        await using var host = await SubscriptionTestHost.StartAsync();
        var first = (await (await host.SubscribeAsync("eshop-pro")).Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        host.Maxio.Cancel(first.Subscription.Reference!);

        var again = await host.SubscribeAsync("eshop-pro");

        Assert.AreEqual(HttpStatusCode.Created, again.StatusCode);
        var second = (await again.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        Assert.AreNotEqual(first.Subscription.Reference, second.Subscription.Reference);
        Assert.AreEqual(2, host.Maxio.SubscriptionCount);
    }
}
