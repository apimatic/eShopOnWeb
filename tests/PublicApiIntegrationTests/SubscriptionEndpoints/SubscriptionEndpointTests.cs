using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MaxioAdvancedBilling;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Endpoint-level tests for the Maxio subscription capability. Each test builds a FRESH
/// WebApplicationFactory (the seeded in-memory Identity store resolves the caller) with the Maxio SDK's
/// named HttpClient replaced by <see cref="MaxioStubHandler"/>, so no live Maxio call is made.
/// </summary>
[TestClass]
public class SubscriptionEndpointTests
{
    private static WebApplicationFactory<Program> CreateFactory(MaxioStubHandler stub)
    {
        var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => stub);
            }));

        ResetSubscriptionClaims(factory);
        return factory;
    }

    /// <summary>
    /// The EF Core in-memory provider shares a database process-wide by name, so subscription claim
    /// rows would leak between per-test factories. Catalog seeding is idempotent and untouched, but
    /// the claim tables are cleared here so each test starts from a clean slate.
    /// </summary>
    private static void ResetSubscriptionClaims(WebApplicationFactory<Program> factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        db.UserMaxioSubscriptions.RemoveRange(db.UserMaxioSubscriptions.ToList());
        db.UserMaxioCustomers.RemoveRange(db.UserMaxioCustomers.ToList());
        db.SaveChanges();
    }

    /// <summary>
    /// Builds a client against the test host's HTTPS address. The default client address is
    /// http://localhost, and the app's UseHttpsRedirection issues a 307 to https — on which scheme
    /// change the Authorization header is dropped, so every bearer call would come through anonymous.
    /// Connecting over https directly avoids the redirect and keeps the token intact.
    /// </summary>
    private static HttpClient CreateClient(WebApplicationFactory<Program> factory, bool authenticated)
    {
        var httpsAddress = factory.Server.Features
            .Get<IServerAddressesFeature>()!.Addresses.First(a => a.StartsWith("https", StringComparison.OrdinalIgnoreCase));
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(httpsAddress) });
        if (authenticated)
        {
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        }

        return client;
    }

    private static HttpClient AuthenticatedClient(WebApplicationFactory<Program> factory) => CreateClient(factory, authenticated: true);

    private static StringContent EmptyJson() =>
        new("{}", System.Text.Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task SubscriptionPlans_Returns401_WithoutToken()
    {
        using var stub = new MaxioStubHandler();
        using var factory = CreateFactory(stub);
        var client = CreateClient(factory, authenticated: false); // no token

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionPlans_ReturnsPlans_WithToken()
    {
        using var stub = new MaxioStubHandler();
        using var factory = CreateFactory(stub);
        var client = AuthenticatedClient(factory);

        var response = await client.GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>();

        Assert.IsFalse(model.Truncated);
        Assert.AreEqual(2, model.SubscriptionPlans.Count);
        Assert.AreEqual("eshop-pro", model.SubscriptionPlans[0].Handle);
        Assert.AreEqual(29900, model.SubscriptionPlans[0].PriceInCents);
        Assert.AreEqual("month", model.SubscriptionPlans[0].IntervalUnit);
        Assert.AreEqual("basic-plan", model.SubscriptionPlans[1].Handle);
    }

    [TestMethod]
    public async Task Subscribe_HappyPath_ReturnsSubscription()
    {
        using var stub = new MaxioStubHandler();
        using var factory = CreateFactory(stub);
        var client = AuthenticatedClient(factory);

        var response = await client.PostAsync("api/subscriptions", EmptyJson());

        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();

        Assert.IsNotNull(model.Subscription);
        Assert.AreEqual("eshop-pro", model.Subscription!.PlanHandle);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.AreEqual(29900, model.Subscription.PriceInCents);
        Assert.IsNotNull(model.Subscription.NextBillingAt);
        Assert.AreEqual(8812345, model.Subscription.MaxioSubscriptionId);
    }

    [TestMethod]
    public async Task Subscribe_SpecifiedPlan_SendsThatPlanHandleToMaxio()
    {
        using var stub = new MaxioStubHandler();
        using var factory = CreateFactory(stub);
        var client = AuthenticatedClient(factory);

        var content = new StringContent("""{"planHandle":"basic-plan"}""", System.Text.Encoding.UTF8, "application/json");
        var response = await client.PostAsync("api/subscriptions", content);

        response.EnsureSuccessStatusCode();

        // The requested handle must flow into the CreateSubscription request body (product_handle).
        Assert.IsNotNull(stub.LastCreateSubscriptionBody);
        StringAssert.Contains(stub.LastCreateSubscriptionBody!, "basic-plan");
    }

    [TestMethod]
    public async Task Subscribe_UnknownPlan_Returns400()
    {
        using var stub = new MaxioStubHandler();
        using var factory = CreateFactory(stub);
        var client = AuthenticatedClient(factory);

        var content = new StringContent("""{"planHandle":"does-not-exist"}""", System.Text.Encoding.UTF8, "application/json");
        var response = await client.PostAsync("api/subscriptions", content);

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task MySubscriptions_ReturnsSubscriptions()
    {
        using var stub = new MaxioStubHandler();
        using var factory = CreateFactory(stub);
        var client = AuthenticatedClient(factory);

        // Ensure a customer mapping exists first (my-subscriptions reads the caller's Maxio customer).
        var subscribe = await client.PostAsync("api/subscriptions", EmptyJson());
        subscribe.EnsureSuccessStatusCode();

        var response = await client.GetAsync("api/my-subscriptions");

        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<GetMySubscriptionsResponse>();
        Assert.AreEqual(1, model.Subscriptions.Count);
        Assert.AreEqual("active", model.Subscriptions[0].State);
    }

    [TestMethod]
    public async Task Subscribe_DoubleClick_SecondReturns409()
    {
        using var stub = new MaxioStubHandler
        {
            // First subscribe: CreateSubscription fails ambiguously AND the settlement re-read fails too,
            // so the claim is left in an unknown (unsettled) state.
            FailCreateSubscriptionConnection = true,
            FailFindSubscriptionConnection = true
        };
        using var factory = CreateFactory(stub);
        var client = AuthenticatedClient(factory);

        var first = await client.PostAsync("api/subscriptions", EmptyJson());
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, first.StatusCode); // SubscriptionPendingException

        // Second subscribe while the first claim is still unsettled and fresh → the store's PK refuses it.
        var second = await client.PostAsync("api/subscriptions", EmptyJson());
        Assert.AreEqual(HttpStatusCode.Conflict, second.StatusCode); // DuplicateException
    }
}