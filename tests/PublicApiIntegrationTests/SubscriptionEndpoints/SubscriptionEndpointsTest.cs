using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// End-to-end tests of the subscription endpoints through the real PublicApi pipeline (JWT auth, endpoint, service,
/// claim store, SDK), with Maxio replaced by <see cref="FakeMaxioServer"/> at the SDK's HttpClient.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private static FakeMaxioServer Maxio => ProgramTest.FakeMaxio;

    /// <summary>Creates a fresh shopper account (so tests do not share billing state) and an authorized client.</summary>
    private static async Task<(HttpClient Client, string CustomerReference)> NewShopperAsync()
    {
        var userName = $"shopper-{Guid.NewGuid():N}@example.com";
        using (var scope = ProgramTest.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var result = await users.CreateAsync(new ApplicationUser { UserName = userName, Email = userName }, "Pass@word1");
            Assert.IsTrue(result.Succeeded, string.Join(", ", result.Errors.Select(e => e.Description)));
        }

        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetTokenFor(userName));
        return (client, "eshop-" + userName.ToUpperInvariant().ToLowerInvariant());
    }

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient client, string planHandle) =>
        client.PostAsync("api/subscriptions", new StringContent(JsonSerializer.Serialize(new { planHandle }), Encoding.UTF8, "application/json"));

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response) =>
        (await response.Content.ReadAsStringAsync()).FromJson<T>()!;

    [TestMethod]
    public async Task PlansRequireAToken()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task PlansListOnlyOfferedProductsOfTheFamily()
    {
        var (client, _) = await NewShopperAsync();

        var response = await client.GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();
        var model = await ReadAsync<ListSubscriptionPlansResponse>(response);

        CollectionAssert.AreEquivalent(new[] { "basic-plan", "eshop-pro" }, model.Plans.Select(p => p.Handle).ToArray());
        var pro = model.Plans.Single(p => p.Handle == "eshop-pro");
        Assert.AreEqual(29900, pro.PriceInCents);
        Assert.AreEqual(299m, pro.Price);
        Assert.AreEqual("month", pro.IntervalUnit);
        Assert.IsFalse(model.Truncated);
    }

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndSubscriptionAndConfirmsPlanPriceStateNextBilling()
    {
        var (client, reference) = await NewShopperAsync();

        var response = await SubscribeAsync(client, "eshop-pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = await ReadAsync<CreateSubscriptionResponse>(response);
        Assert.AreEqual("created", model.Status);
        Assert.AreEqual("eshop-pro", model.Subscription!.PlanHandle);
        Assert.AreEqual("Pro Plan", model.Subscription.PlanName);
        Assert.AreEqual(29900, model.Subscription.PriceInCents);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.IsNotNull(model.Subscription.NextBillingAt);
        Assert.AreEqual(1, Maxio.CustomerCreatesFor(reference));
        Assert.AreEqual(1, Maxio.SubscriptionCreatesFor(reference));

        var sent = Maxio.SubscriptionCreates.Last(s => (string?)s["reference"] == model.Subscription.Reference);
        Assert.AreEqual("eshop-pro", (string?)sent["product_handle"]);
        Assert.AreEqual("remittance", (string?)sent["payment_collection_method"], "RI site => remittance (no card is captured)");

        var mine = await ReadAsync<MySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(model.Subscription.SubscriptionId, mine.Subscriptions.Single().SubscriptionId);
        Assert.IsFalse(mine.PendingConfirmation);
    }

    [TestMethod]
    public async Task ConcurrentDoubleClickCreatesExactlyOneCustomerAndOneSubscription()
    {
        var (client, reference) = await NewShopperAsync();
        Maxio.SubscriptionCreateDelay = TimeSpan.FromMilliseconds(300);
        try
        {
            var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => SubscribeAsync(client, "eshop-pro")));

            Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
            Assert.IsTrue(responses.All(r => r.StatusCode is HttpStatusCode.Created or HttpStatusCode.Conflict or HttpStatusCode.OK),
                string.Join(",", responses.Select(r => (int)r.StatusCode)));
        }
        finally
        {
            Maxio.SubscriptionCreateDelay = TimeSpan.Zero;
        }

        Assert.AreEqual(1, Maxio.CustomerCreatesFor(reference));
        Assert.AreEqual(1, Maxio.SubscriptionCreatesFor(reference));
    }

    [TestMethod]
    public async Task RepeatSubscribeToSamePlanReturnsExistingSubscriptionWithoutCreating()
    {
        var (client, reference) = await NewShopperAsync();
        var first = await ReadAsync<CreateSubscriptionResponse>(await SubscribeAsync(client, "basic-plan"));

        var again = await SubscribeAsync(client, "basic-plan");

        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        var model = await ReadAsync<CreateSubscriptionResponse>(again);
        Assert.AreEqual("already_subscribed", model.Status);
        Assert.AreEqual(first.Subscription!.SubscriptionId, model.Subscription!.SubscriptionId);
        Assert.AreEqual(1, Maxio.SubscriptionCreatesFor(reference));
    }

    [TestMethod]
    public async Task SubscribeToAnotherPlanWhileActiveIsAConflict()
    {
        var (client, reference) = await NewShopperAsync();
        (await SubscribeAsync(client, "basic-plan")).EnsureSuccessStatusCode();

        var response = await SubscribeAsync(client, "eshop-pro");

        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        Assert.AreEqual(1, Maxio.SubscriptionCreatesFor(reference));
    }

    [TestMethod]
    [DataRow("no-such-plan")]
    [DataRow("gold-card-plan")]
    [DataRow("old-plan")]
    public async Task PlansNotOfferedAreRejectedBeforeAnyProviderWrite(string planHandle)
    {
        var (client, reference) = await NewShopperAsync();

        var response = await SubscribeAsync(client, planHandle);

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, Maxio.CustomerCreatesFor(reference));
    }

    [TestMethod]
    public async Task ConnectionLostAfterMaxioCreatedTheSubscriptionIsSettledAsCreated()
    {
        var (client, reference) = await NewShopperAsync();
        Maxio.NextSubscriptionCreateFault = SubscriptionCreateFault.DropAfterCommit;

        var response = await SubscribeAsync(client, "eshop-pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = await ReadAsync<CreateSubscriptionResponse>(response);
        Assert.AreEqual("active", model.Subscription!.State);
        Assert.AreEqual(1, Maxio.SubscriptionCreatesFor(reference), "the POST was sent once and never resent");

        var again = await SubscribeAsync(client, "eshop-pro");
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(1, Maxio.SubscriptionCreatesFor(reference));
    }

    [TestMethod]
    public async Task ConnectionLostBeforeMaxioCreatedAnythingReleasesTheClaimSoARetrySucceeds()
    {
        var (client, reference) = await NewShopperAsync();
        Maxio.NextSubscriptionCreateFault = SubscriptionCreateFault.DropBeforeCommit;

        var failed = await SubscribeAsync(client, "eshop-pro");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.AreEqual(0, Maxio.SubscriptionCreatesFor(reference));

        var retried = await SubscribeAsync(client, "eshop-pro");
        Assert.AreEqual(HttpStatusCode.Created, retried.StatusCode);
        Assert.AreEqual(1, Maxio.SubscriptionCreatesFor(reference));
    }

    [TestMethod]
    public async Task UnconfirmableCreateIsReportedPendingAndSettledByMySubscriptions()
    {
        var (client, reference) = await NewShopperAsync();
        Maxio.NextSubscriptionCreateFault = SubscriptionCreateFault.DropAfterCommit;
        Maxio.FailSubscriptionLookups = 1;

        var response = await SubscribeAsync(client, "eshop-pro");

        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode);
        var pending = await ReadAsync<CreateSubscriptionResponse>(response);
        Assert.AreEqual("pending_confirmation", pending.Status);

        var mine = await ReadAsync<MySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"));
        Assert.IsFalse(mine.PendingConfirmation, "the Unknown enrollment is settled on read");
        Assert.AreEqual("eshop-pro", mine.Subscriptions.Single().PlanHandle);

        var again = await SubscribeAsync(client, "eshop-pro");
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(1, Maxio.SubscriptionCreatesFor(reference));
    }

    [TestMethod]
    public async Task ConnectionLostAfterMaxioCreatedTheCustomerIsSettledWithoutASecondCustomer()
    {
        var (client, reference) = await NewShopperAsync();
        Maxio.DropNextCustomerCreateAfterCommit = true;

        var response = await SubscribeAsync(client, "basic-plan");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, "the customer create is settled by reference lookup and the flow continues");
        Assert.AreEqual(1, Maxio.CustomerCreatesFor(reference));
        Assert.AreEqual(1, Maxio.SubscriptionCreatesFor(reference));
    }

    [TestMethod]
    public async Task MaxioRefusalIsReturnedAs422AndReleasesTheClaim()
    {
        var (client, reference) = await NewShopperAsync();
        Maxio.NextSubscriptionCreateFault = SubscriptionCreateFault.Reject422;

        var refused = await SubscribeAsync(client, "eshop-pro");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        var error = await ReadAsync<ErrorDetails>(refused);
        StringAssert.Contains(error.Message, "No payment method was on file");

        var retried = await SubscribeAsync(client, "eshop-pro");
        Assert.AreEqual(HttpStatusCode.Created, retried.StatusCode);
    }

    [TestMethod]
    public async Task ExistingMaxioSubscriptionIsAdoptedWhenLocalClaimsWereLost()
    {
        var (client, reference) = await NewShopperAsync();
        var existingId = Maxio.SeedExistingSubscription(reference, "eshop-pro");

        var response = await SubscribeAsync(client, "eshop-pro");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var model = await ReadAsync<CreateSubscriptionResponse>(response);
        Assert.AreEqual(existingId, model.Subscription!.SubscriptionId);
        Assert.AreEqual(0, Maxio.CustomerCreatesFor(reference));
        Assert.AreEqual(0, Maxio.SubscriptionCreatesFor(reference), "a live subscription at Maxio is adopted, not duplicated");
    }

    [TestMethod]
    public async Task MySubscriptionsIsEmptyForAShopperWithoutABillingAccount()
    {
        var (client, reference) = await NewShopperAsync();

        var response = await client.GetAsync("api/my-subscriptions");

        response.EnsureSuccessStatusCode();
        var model = await ReadAsync<MySubscriptionsResponse>(response);
        Assert.AreEqual(0, model.Subscriptions.Count);
        Assert.AreEqual(0, Maxio.CustomerCreatesFor(reference), "reading never creates a customer");
    }

    [TestMethod]
    public async Task CatalogCutShortAtThePageCapIsReportedAsTruncated()
    {
        var endless = new FakeMaxioServer { EndlessCatalog = true };
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:CatalogMaxPages"] = "2",
                ["Maxio:CatalogCacheSeconds"] = "0",
            }));
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => endless.CreateHandler()));
        });
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var model = await ReadAsync<ListSubscriptionPlansResponse>(response);
        Assert.IsTrue(model.Truncated);
        Assert.AreEqual(400, model.Plans.Count);

        var subscribe = await SubscribeAsync(client, "plan-not-in-the-first-pages");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, subscribe.StatusCode, "an absent plan in a truncated catalog is not reported as 'unknown plan'");
    }

    [TestMethod]
    public void HostRefusesToStartWithoutMaxioApiKey()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?> { ["Maxio:ApiKey"] = "   " })));

        var ex = Assert.ThrowsException<Microsoft.Extensions.Options.OptionsValidationException>(() => factory.CreateClient());
        StringAssert.Contains(ex.Message, "Maxio:ApiKey is not configured");
    }
}
