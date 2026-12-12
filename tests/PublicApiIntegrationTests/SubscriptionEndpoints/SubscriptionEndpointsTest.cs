using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static StringContent SubscribeBody(string planHandle) =>
        new(JsonSerializer.Serialize(new { planHandle }), Encoding.UTF8, "application/json");

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response) =>
        (await response.Content.ReadAsStringAsync()).FromJson<T>()!;

    [TestMethod]
    public async Task PlansRequireAuthentication()
    {
        await using var host = await SubscriptionTestHost.StartAsync();
        var response = await host.Factory.CreateClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, host.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsNonArchivedPlansOfTheConfiguredFamily()
    {
        await using var host = await SubscriptionTestHost.StartAsync();
        var response = await host.CreateAuthenticatedClient().GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var model = await ReadAsync<ListSubscriptionPlansResponse>(response);
        CollectionAssert.AreEquivalent(new[] { "basic-plan", "eshop-pro", "card-plan" }, model.Plans.Select(p => p.Handle).ToArray());
        Assert.IsFalse(model.IsPartial);
        var pro = model.Plans.Single(p => p.Handle == "eshop-pro");
        Assert.AreEqual(299.00m, pro.Price);
        Assert.AreEqual("month", pro.IntervalUnit);

        // The family is addressed by handle (from Maxio:ProductFamilyHandle), never by a numeric id.
        var listing = host.Maxio.Requests.First(r => r.Path.EndsWith("/products.json"));
        Assert.AreEqual("/product_families/handle%3Atest-family/products.json", listing.Path);
    }

    [TestMethod]
    public async Task PlanListingCutShortByThePageCapIsMarkedPartial()
    {
        var maxio = new FakeMaxio();
        maxio.Products.Clear();
        for (var i = 0; i < MaxioBillingGateway.PlansPerPage * MaxioBillingGateway.MaxPlanPages + 1; i++)
        {
            maxio.Products.Add(FakeMaxio.Product(10_000 + i, $"plan-{i}", $"Plan {i}", 100 + i));
        }

        await using var host = await SubscriptionTestHost.StartAsync(maxio);
        var response = await host.CreateAuthenticatedClient().GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var model = await ReadAsync<ListSubscriptionPlansResponse>(response);
        Assert.IsTrue(model.IsPartial);
        Assert.AreEqual(MaxioBillingGateway.PlansPerPage * MaxioBillingGateway.MaxPlanPages, model.Plans.Count);
        Assert.AreEqual(MaxioBillingGateway.MaxPlanPages, maxio.Count(HttpMethod.Get, "/product_families/handle%3Atest-family/products.json"));
    }

    [TestMethod]
    public async Task SubscribeCreatesOneCustomerAndOneSubscription()
    {
        await using var host = await SubscriptionTestHost.StartAsync();
        var response = await host.CreateAuthenticatedClient().PostAsync("api/subscriptions", SubscribeBody("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = await ReadAsync<CreateSubscriptionResponse>(response);
        Assert.AreEqual("created", model.Status);
        Assert.AreEqual("eshop-pro", model.Subscription!.PlanHandle);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.AreEqual(299.00m, model.Subscription.Price);
        Assert.AreEqual(new DateTimeOffset(2027, 1, 12, 11, 47, 5, TimeSpan.FromHours(5)), model.Subscription.NextBillingAt);

        Assert.AreEqual(1, host.Maxio.Count(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(1, host.Maxio.Count(HttpMethod.Post, "/subscriptions.json"));

        var customerBody = JsonNode.Parse(host.Maxio.Requests.Single(r => r.Method == HttpMethod.Post && r.Path == "/customers.json").Body!)!["customer"]!;
        Assert.AreEqual(host.CustomerReference, customerBody["reference"]!.GetValue<string>());
        Assert.AreEqual(host.UserName, customerBody["email"]!.GetValue<string>());

        var subscriptionBody = JsonNode.Parse(host.Maxio.Requests.Single(r => r.Method == HttpMethod.Post && r.Path == "/subscriptions.json").Body!)!["subscription"]!;
        Assert.AreEqual("eshop-pro", subscriptionBody["product_handle"]!.GetValue<string>());
        Assert.AreEqual(BillingIdentity.SubscriptionClaimKeyFor(host.CustomerReference, "eshop-pro"), subscriptionBody["reference"]!.GetValue<string>());
        Assert.AreEqual("remittance", subscriptionBody["payment_collection_method"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task StatementsSitesAreInvoicedWithTheInvoiceCollectionMethod()
    {
        var maxio = new FakeMaxio { RelationshipInvoicing = false };
        await using var host = await SubscriptionTestHost.StartAsync(maxio);
        var response = await host.CreateAuthenticatedClient().PostAsync("api/subscriptions", SubscribeBody("basic-plan"));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var subscriptionBody = JsonNode.Parse(maxio.Requests.Single(r => r.Method == HttpMethod.Post && r.Path == "/subscriptions.json").Body!)!["subscription"]!;
        Assert.AreEqual("invoice", subscriptionBody["payment_collection_method"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task SubscribingAgainReturnsTheExistingSubscription()
    {
        await using var host = await SubscriptionTestHost.StartAsync();
        var client = host.CreateAuthenticatedClient();
        var first = await ReadAsync<CreateSubscriptionResponse>(await client.PostAsync("api/subscriptions", SubscribeBody("eshop-pro")));

        var again = await client.PostAsync("api/subscriptions", SubscribeBody("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        var model = await ReadAsync<CreateSubscriptionResponse>(again);
        Assert.AreEqual("already_subscribed", model.Status);
        Assert.AreEqual(first.Subscription!.Id, model.Subscription!.Id);
        Assert.AreEqual(1, host.Maxio.Count(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(1, host.Maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task ConcurrentDoubleClickCreatesExactlyOneSubscription()
    {
        var maxio = new FakeMaxio { CreateSubscriptionDelay = TimeSpan.FromMilliseconds(500) };
        await using var host = await SubscriptionTestHost.StartAsync(maxio);
        var client = host.CreateAuthenticatedClient();

        var responses = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => client.PostAsync("api/subscriptions", SubscribeBody("eshop-pro"))));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.IsTrue(responses.All(r => r.StatusCode is HttpStatusCode.Created or HttpStatusCode.Conflict or HttpStatusCode.OK),
            string.Join(", ", responses.Select(r => r.StatusCode)));
        Assert.AreEqual(1, maxio.CustomerCount);
        Assert.AreEqual(1, maxio.SubscriptionCount);
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task UnknownPlanIsRejectedBeforeAnyWrite()
    {
        await using var host = await SubscriptionTestHost.StartAsync();
        var response = await host.CreateAuthenticatedClient().PostAsync("api/subscriptions", SubscribeBody("old-plan"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.IsFalse(host.Maxio.Requests.Any(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task PlanRequiringACardIsRejectedBeforeAnyWrite()
    {
        await using var host = await SubscriptionTestHost.StartAsync();
        var response = await host.CreateAuthenticatedClient().PostAsync("api/subscriptions", SubscribeBody("card-plan"));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.IsFalse(host.Maxio.Requests.Any(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task ProviderRejectionIsSurfacedAndReleasesTheClaim()
    {
        var maxio = new FakeMaxio { RejectSubscriptionWith = new[] { "No payment method was on file for the $299.00 balance" } };
        await using var host = await SubscriptionTestHost.StartAsync(maxio);
        var client = host.CreateAuthenticatedClient();

        var rejected = await client.PostAsync("api/subscriptions", SubscribeBody("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        var error = JsonNode.Parse(await rejected.Content.ReadAsStringAsync())!;
        Assert.AreEqual("No payment method was on file for the $299.00 balance", error["Errors"]![0]!.GetValue<string>());

        // The claim was released, so the user can try again once the cause is fixed.
        maxio.RejectSubscriptionWith = null;
        var retried = await client.PostAsync("api/subscriptions", SubscribeBody("eshop-pro"));
        Assert.AreEqual(HttpStatusCode.Created, retried.StatusCode);
        Assert.AreEqual(1, maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task ConnectionLostAfterSubscriptionWasCreatedIsSettledByReRead()
    {
        var maxio = new FakeMaxio { CreateSubscriptionFault = WriteFault.FailAfterApplying };
        await using var host = await SubscriptionTestHost.StartAsync(maxio);

        var response = await host.CreateAuthenticatedClient().PostAsync("api/subscriptions", SubscribeBody("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = await ReadAsync<CreateSubscriptionResponse>(response);
        Assert.AreEqual("created", model.Status);
        Assert.AreEqual("eshop-pro", model.Subscription!.PlanHandle);
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, "/subscriptions.json"), "the SDK must not resend the create");
        Assert.AreEqual(1, maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task ConnectionLostBeforeSubscriptionWasCreatedReleasesTheClaim()
    {
        var maxio = new FakeMaxio { CreateSubscriptionFault = WriteFault.FailBeforeApplying };
        await using var host = await SubscriptionTestHost.StartAsync(maxio);
        var client = host.CreateAuthenticatedClient();

        var failed = await client.PostAsync("api/subscriptions", SubscribeBody("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, "/subscriptions.json"));
        Assert.AreEqual(0, maxio.SubscriptionCount);

        maxio.CreateSubscriptionFault = WriteFault.None;
        var retried = await client.PostAsync("api/subscriptions", SubscribeBody("eshop-pro"));
        Assert.AreEqual(HttpStatusCode.Created, retried.StatusCode);
        Assert.AreEqual(1, maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task UnsettledSubscriptionIsReportedPendingAndSettledByTheReconciler()
    {
        // The create lands but its response is lost, and every re-read that could settle it fails too.
        var maxio = new FakeMaxio
        {
            CreateSubscriptionFault = WriteFault.FailAfterApplying,
            FailSubscriptionReadsOnceCreateIsSent = true,
        };
        await using var host = await SubscriptionTestHost.StartAsync(maxio);
        var client = host.CreateAuthenticatedClient();

        var pending = await client.PostAsync("api/subscriptions", SubscribeBody("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.Accepted, pending.StatusCode);
        Assert.AreEqual("pending_confirmation", (await ReadAsync<CreateSubscriptionResponse>(pending)).Status);
        var claimKey = BillingIdentity.SubscriptionClaimKeyFor(host.CustomerReference, "eshop-pro");
        Assert.AreEqual(BillingClaimStatus.Unknown, (await GetClaimAsync(host, claimKey))!.Status);

        // Maxio becomes readable again; the reconciler settles the Unknown claim from the reference.
        maxio.FailSubscriptionReadsOnceCreateIsSent = false;
        maxio.FailSubscriptionReads = false;
        await host.Reconciler.SweepAsync(CancellationToken.None);

        var settled = await GetClaimAsync(host, claimKey);
        Assert.AreEqual(BillingClaimStatus.Created, settled!.Status);

        var again = await client.PostAsync("api/subscriptions", SubscribeBody("eshop-pro"));
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, "/subscriptions.json"));
        Assert.AreEqual(1, maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task ConnectionLostAfterCustomerWasCreatedIsSettledByReRead()
    {
        var maxio = new FakeMaxio { CreateCustomerFault = WriteFault.FailAfterApplying };
        await using var host = await SubscriptionTestHost.StartAsync(maxio);

        var response = await host.CreateAuthenticatedClient().PostAsync("api/subscriptions", SubscribeBody("basic-plan"));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, "/customers.json"), "the SDK must not resend the create");
        Assert.AreEqual(1, maxio.CustomerCount);
        Assert.AreEqual(1, maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task ExistingMaxioCustomerAndSubscriptionAreAdoptedAfterLocalStateIsLost()
    {
        var maxio = new FakeMaxio();
        await using (var first = await SubscriptionTestHost.StartAsync(maxio))
        {
            var created = await first.CreateAuthenticatedClient().PostAsync("api/subscriptions", SubscribeBody("eshop-pro"));
            Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);

            // Simulate a restart of the in-memory store: drop this user's claims.
            using var scope = first.Factory.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IBillingClaimStore>();
            await store.DeleteSubscriptionClaimAsync(BillingIdentity.SubscriptionClaimKeyFor(first.CustomerReference, "eshop-pro"));
            await store.DeleteCustomerLinkAsync(first.CustomerReference);

            var again = await first.CreateAuthenticatedClient().PostAsync("api/subscriptions", SubscribeBody("eshop-pro"));
            Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
            Assert.AreEqual("already_subscribed", (await ReadAsync<CreateSubscriptionResponse>(again)).Status);
        }

        Assert.AreEqual(1, maxio.CustomerCount);
        Assert.AreEqual(1, maxio.SubscriptionCount);
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task MySubscriptionsListsTheCallersSubscriptionsFromMaxio()
    {
        await using var host = await SubscriptionTestHost.StartAsync();
        var client = host.CreateAuthenticatedClient();

        var empty = await ReadAsync<ListMySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(0, empty.Subscriptions.Count);

        await client.PostAsync("api/subscriptions", SubscribeBody("eshop-pro"));
        await client.PostAsync("api/subscriptions", SubscribeBody("basic-plan"));

        var response = await client.GetAsync("api/my-subscriptions");
        response.EnsureSuccessStatusCode();
        var model = await ReadAsync<ListMySubscriptionsResponse>(response);
        CollectionAssert.AreEquivalent(new[] { "eshop-pro", "basic-plan" }, model.Subscriptions.Select(s => s.PlanHandle).ToArray());
        Assert.IsTrue(model.Subscriptions.All(s => s.State == "active" && s.NextBillingAt is not null));
    }

    [TestMethod]
    public async Task MySubscriptionsRequiresAuthentication()
    {
        await using var host = await SubscriptionTestHost.StartAsync();
        var response = await host.Factory.CreateClient().GetAsync("api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private static async Task<SubscriptionClaim?> GetClaimAsync(SubscriptionTestHost host, string claimKey)
    {
        using var scope = host.Factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IBillingClaimStore>().GetSubscriptionClaimAsync(claimKey);
    }
}
