using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string plan) =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle = plan });

    private static async Task<T> Read<T>(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<T>(Json))!;

    [TestMethod]
    public async Task EndpointsRequireAuthentication()
    {
        using var factory = new SubscriptionApiFactory();
        var anonymous = factory.CreateClient();

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(anonymous, "eshop-pro")).StatusCode);
        Assert.AreEqual(0, factory.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsPlansFromTheConfiguredFamilyThroughTheConfiguredBaseUrl()
    {
        using var factory = new SubscriptionApiFactory();
        var (client, _) = await factory.NewShopperClientAsync();

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await Read<ListSubscriptionPlansResponse>(response);
        Assert.IsFalse(body.Truncated);
        CollectionAssert.AreEquivalent(new[] { "eshop-pro", "basic-plan", "card-plan" }, body.Plans.Select(p => p.Handle).ToArray());
        var pro = body.Plans.Single(p => p.Handle == "eshop-pro");
        Assert.AreEqual(29900L, pro.PriceInCents);
        Assert.AreEqual(299.00m, pro.Price);
        Assert.AreEqual("month", pro.IntervalUnit);

        // Maxio:BaseUrl (a loopback address in the test configuration) is used verbatim, and the
        // family is addressed by its handle.
        var request = factory.Maxio.Requests.Single();
        Assert.AreEqual("http://127.0.0.1:9", request.Uri.GetLeftPart(UriPartial.Authority));
        Assert.AreEqual("/product_families/handle:test-family/products.json", Uri.UnescapeDataString(request.Uri.AbsolutePath));
        StringAssert.Contains(request.Uri.Query, "per_page=200");
    }

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndSubscriptionAndConfirmsIt()
    {
        using var factory = new SubscriptionApiFactory();
        var (client, userName) = await factory.NewShopperClientAsync();

        var response = await Subscribe(client, "eshop-pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var body = await Read<CreateSubscriptionResponse>(response);
        Assert.IsTrue(body.Created);
        Assert.AreEqual("eshop-pro", body.Subscription.PlanHandle);
        Assert.AreEqual("Pro Plan", body.Subscription.PlanName);
        Assert.AreEqual("active", body.Subscription.State);
        Assert.AreEqual(299.00m, body.Subscription.Price);
        Assert.AreEqual("USD", body.Subscription.Currency);
        Assert.AreEqual(DateTimeOffset.Parse("2027-01-12T10:00:00-05:00"), body.Subscription.NextBillingAt);
        Assert.AreEqual(1, factory.Maxio.CustomerCreates);
        Assert.AreEqual(1, factory.Maxio.SubscriptionCreates);
        // No card is collected, so the signup is invoiced rather than charged automatically.
        CollectionAssert.AreEqual(new[] { "remittance" }, factory.Maxio.CollectionMethodsSent);

        var mine = await Read<ListMySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(body.Subscription.SubscriptionId, mine.Subscriptions.Single().SubscriptionId);
        Assert.AreEqual(0, mine.PlansAwaitingConfirmation.Count);

        // The customer was created with the shopper's identity from the token as its reference.
        Assert.IsTrue(factory.Maxio.Requests.Any(r => r.Method == HttpMethod.Get
            && r.Uri.AbsolutePath == "/customers/lookup.json"
            && Uri.UnescapeDataString(r.Uri.Query).Contains(userName)));
    }

    [TestMethod]
    public async Task DoubleClickNeverCreatesTwoCustomersOrSubscriptions()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.CreateDelay = TimeSpan.FromMilliseconds(500);
        var (client, _) = await factory.NewShopperClientAsync();

        var responses = await Task.WhenAll(Subscribe(client, "eshop-pro"), Subscribe(client, "eshop-pro"));

        Assert.AreEqual(1, factory.Maxio.CustomerCreates);
        Assert.AreEqual(1, factory.Maxio.SubscriptionCreates);
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.IsTrue(responses.All(r => r.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK or HttpStatusCode.Conflict),
            string.Join(",", responses.Select(r => r.StatusCode)));

        // A later repeat returns the existing subscription instead of creating another.
        var again = await Subscribe(client, "eshop-pro");
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.IsFalse((await Read<CreateSubscriptionResponse>(again)).Created);
        Assert.AreEqual(1, factory.Maxio.SubscriptionCreates);
        Assert.AreEqual(1, factory.Maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task StatementsArchitectureSitesAreInvoiced()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.RelationshipInvoicing = false;
        var (client, _) = await factory.NewShopperClientAsync();

        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe(client, "basic-plan")).StatusCode);
        CollectionAssert.AreEqual(new[] { "invoice" }, factory.Maxio.CollectionMethodsSent);
    }

    [TestMethod]
    public async Task ShopperCanHoldDifferentPlansWithOneCustomer()
    {
        using var factory = new SubscriptionApiFactory();
        var (client, _) = await factory.NewShopperClientAsync();

        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe(client, "eshop-pro")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe(client, "basic-plan")).StatusCode);

        Assert.AreEqual(1, factory.Maxio.CustomerCreates);
        Assert.AreEqual(2, factory.Maxio.SubscriptionCreates);
        var mine = await Read<ListMySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(2, mine.Subscriptions.Count);
    }

    [TestMethod]
    public async Task RejectsPlansThisStoreDoesNotOffer()
    {
        using var factory = new SubscriptionApiFactory();
        var (client, _) = await factory.NewShopperClientAsync();

        var unknown = await Subscribe(client, "not-a-plan");
        var needsCard = await Subscribe(client, "card-plan");
        var missing = await client.PostAsJsonAsync("api/subscriptions", new { });

        Assert.AreEqual(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, needsCard.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.AreEqual(0, factory.Maxio.CustomerCreates);
        Assert.AreEqual(0, factory.Maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task ConnectionLostAfterMaxioCreatedTheSubscriptionIsSettledAsCreated()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.CreateFaults.Enqueue(CreateFault.DropAfterCommit);
        var (client, _) = await factory.NewShopperClientAsync();

        var response = await Subscribe(client, "eshop-pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual("active", (await Read<CreateSubscriptionResponse>(response)).Subscription.State);
        // The POST was not resent; the outcome was settled by looking the subscription up by reference.
        Assert.AreEqual(1, factory.Maxio.SubscriptionCreates);
        Assert.AreEqual(1, factory.Maxio.Requests.Count(r => r.Uri.AbsolutePath == "/subscriptions/lookup.json"));

        var again = await Subscribe(client, "eshop-pro");
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(1, factory.Maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task ConnectionLostBeforeMaxioActedIsReportedAsSafeToRetry()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.CreateFaults.Enqueue(CreateFault.DropBeforeCommit);
        var (client, _) = await factory.NewShopperClientAsync();

        var first = await Subscribe(client, "eshop-pro");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        StringAssert.Contains((await Read<ErrorDetails>(first)).Message, "safe to try again");
        Assert.AreEqual(0, factory.Maxio.SubscriptionCount);

        // The claim was released, so the retry goes through and creates exactly one subscription.
        var retry = await Subscribe(client, "eshop-pro");
        Assert.AreEqual(HttpStatusCode.Created, retry.StatusCode);
        Assert.AreEqual(1, factory.Maxio.SubscriptionCount);
        Assert.AreEqual(1, factory.Maxio.CustomerCreates);
    }

    [TestMethod]
    public async Task ConnectionLostAfterMaxioCreatedTheCustomerIsSettledByReference()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.DropNextCustomerCreateAfterCommit = true;
        var (client, _) = await factory.NewShopperClientAsync();

        var response = await Subscribe(client, "eshop-pro");

        // The customer create was not resent; the customer was found by its reference and used.
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, factory.Maxio.CustomerCreates);
        Assert.AreEqual(1, factory.Maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task UnsettledOutcomeIsReportedAndReconciledLater()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.CreateFaults.Enqueue(CreateFault.DropAfterCommit);
        factory.Maxio.FailSubscriptionLookups = true;
        var (client, _) = await factory.NewShopperClientAsync();

        var response = await Subscribe(client, "eshop-pro");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        StringAssert.Contains((await Read<ErrorDetails>(response)).Message, "reconciled");

        // While Maxio cannot confirm it, my-subscriptions says so instead of guessing.
        var pending = await Read<ListMySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"));
        CollectionAssert.AreEqual(new[] { "eshop-pro" }, pending.PlansAwaitingConfirmation);

        // Once the lookup works again, the next subscribe settles the claim instead of creating twice.
        factory.Maxio.FailSubscriptionLookups = false;
        var again = await Subscribe(client, "eshop-pro");
        Assert.AreEqual(HttpStatusCode.Created, again.StatusCode);
        Assert.AreEqual(1, factory.Maxio.SubscriptionCreates);
        Assert.AreEqual(1, factory.Maxio.SubscriptionCount);

        var settled = await Read<ListMySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(0, settled.PlansAwaitingConfirmation.Count);
        Assert.AreEqual(1, settled.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ProviderRefusalIsPassedBackAndReleasesTheClaim()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.CreateFaults.Enqueue(CreateFault.Reject422);
        var (client, _) = await factory.NewShopperClientAsync();

        var refused = await Subscribe(client, "eshop-pro");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        StringAssert.Contains((await Read<ErrorDetails>(refused)).Message, "Product is not available for signup.");

        var retry = await Subscribe(client, "eshop-pro");
        Assert.AreEqual(HttpStatusCode.Created, retry.StatusCode);
    }

    [TestMethod]
    public async Task LostLocalClaimsDoNotCauseASecondSubscription()
    {
        using var factory = new SubscriptionApiFactory();
        var (client, userName) = await factory.NewShopperClientAsync();
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe(client, "eshop-pro")).StatusCode);

        // Simulate an in-memory database restart: the local claims are gone, Maxio still has everything.
        using (var scope = factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ISubscriptionEnrollmentStore>();
            Assert.IsTrue(await store.TryReleaseEnrollmentAsync((await store.GetEnrollmentAsync(userName, "eshop-pro"))!));
            Assert.IsTrue(await store.TryReleaseCustomerLinkAsync((await store.GetCustomerLinkAsync(userName))!));
        }

        var again = await Subscribe(client, "eshop-pro");

        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.IsFalse((await Read<CreateSubscriptionResponse>(again)).Created);
        Assert.AreEqual(1, factory.Maxio.CustomerCreates);
        Assert.AreEqual(1, factory.Maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task ShopperCanResubscribeAfterTheSubscriptionWasCanceled()
    {
        using var factory = new SubscriptionApiFactory();
        var (client, _) = await factory.NewShopperClientAsync();
        var first = await Read<CreateSubscriptionResponse>(await Subscribe(client, "eshop-pro"));

        factory.Maxio.CancelSubscription(first.Subscription.SubscriptionId);
        var second = await Subscribe(client, "eshop-pro");

        Assert.AreEqual(HttpStatusCode.Created, second.StatusCode);
        Assert.AreEqual(2, factory.Maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task MySubscriptionsIsEmptyForAShopperWithoutABillingAccount()
    {
        using var factory = new SubscriptionApiFactory();
        var (client, _) = await factory.NewShopperClientAsync();

        var mine = await Read<ListMySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"));

        Assert.AreEqual(0, mine.Subscriptions.Count);
        Assert.AreEqual(0, factory.Maxio.CustomerCreates);
    }

    [TestMethod]
    public void HostRefusesToStartWithoutMaxioCredentials()
    {
        using var factory = new SubscriptionApiFactory(new Dictionary<string, string?> { ["Maxio:ApiKey"] = "" });

        var ex = Assert.ThrowsException<Microsoft.Extensions.Options.OptionsValidationException>(() => factory.CreateClient());
        StringAssert.Contains(ex.Message, "Maxio:ApiKey");
    }
}
