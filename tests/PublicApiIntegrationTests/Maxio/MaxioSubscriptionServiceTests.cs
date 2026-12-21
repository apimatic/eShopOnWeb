using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;

namespace PublicApiIntegrationTests.Maxio;

/// <summary>
/// Service-level tests for the Maxio subscription capability, driven through the SDK's
/// HttpClient seam (a <see cref="StubHandler"/>) over a real in-memory <see cref="CatalogContext"/>
/// — the primary keys of the claim tables are enforced by the InMemory provider exactly as they
/// are in production, so the duplicate-claim refusal under test is the production mechanism.
/// </summary>
[TestClass]
public class MaxioSubscriptionServiceTests
{
    private const string UserName = "demouser@microsoft.com";

    // ---- Wire fixtures shaped like the SDK response envelopes (product_family / product /
    // ---- customer / subscription members), per the integration contract sheet.

    private const string FamilyJson =
        """[{"product_family": {"id": 3023074, "handle": "eshop-subscribe", "archived_at": null}}]""";

    private const string PlansJson =
        """
        [
          {"product": {"handle": "eshop-pro", "name": "Pro Plan", "description": "Pro", "price_in_cents": 29900, "interval": 1, "interval_unit": "month", "archived_at": null}},
          {"product": {"handle": "basic-plan", "name": "Basic Plan", "description": "Basic", "price_in_cents": 2900, "interval": 1, "interval_unit": "month", "archived_at": null}}
        ]
        """;

    private static string CustomerJson(int id) =>
        "{\"customer\":{\"id\":" + id.ToString(System.Globalization.CultureInfo.InvariantCulture) +
        ",\"reference\":\"eshop-cust-stub\",\"email\":\"" + UserName + "\"}}";

    private static string SubscriptionJson(int id) =>
        "{\"subscription\":{\"id\":" + id.ToString(System.Globalization.CultureInfo.InvariantCulture) +
        ",\"state\":\"active\",\"reference\":\"eshop-sub-stub\"," +
        "\"product\":{\"handle\":\"eshop-pro\",\"name\":\"Pro Plan\"}," +
        "\"product_price_in_cents\":29900," +
        "\"current_period_ends_at\":\"2027-01-21T00:00:00+00:00\"," +
        "\"created_at\":\"2026-12-21T00:00:00+00:00\"}}";

    private sealed class StubState
    {
        public int? CustomerId;
        public int? SubscriptionId;

        /// <summary>When true, the customer create acts at the provider and then loses its response.</summary>
        public bool LoseCustomerCreateResponse;

        /// <summary>When true, the subscription create acts at the provider and then loses its response.</summary>
        public bool LoseSubscriptionCreateResponse;
    }

    // ============================== The tests ==============================

    /// <summary>
    /// The cross-operation invariant: a plan handle the configured family does not offer is
    /// rejected before any claim is written and before any Maxio write is called.
    /// </summary>
    [TestMethod]
    public async Task Subscribe_RejectsUnknownPlanHandle_BeforeAnyWrite()
    {
        var (handler, _) = CreateStub();
        var (service, context) = CreateService(handler);

        await Assert.ThrowsExceptionAsync<SubscriptionPlanNotFoundException>(
            () => service.SubscribeAsync(UserName, "not-a-plan"));

        Assert.AreEqual(0, handler.CountRequests(HttpMethod.Post, "/customers.json"),
            "No customer create may reach the provider for an unknown handle.");
        Assert.AreEqual(0, handler.CountRequests(HttpMethod.Post, "/subscriptions.json"),
            "No subscription create may reach the provider for an unknown handle.");
        Assert.AreEqual(0, await context.MaxioCustomerClaims.CountAsync(),
            "No claim may be written for an unknown handle.");
        Assert.AreEqual(0, await context.MaxioSubscriptionClaims.CountAsync(),
            "No claim may be written for an unknown handle.");
    }

    /// <summary>
    /// The double-click, sequentially: the second call meets the first caller's completed claim
    /// and returns the existing subscription — no second customer, no second subscription.
    /// </summary>
    [TestMethod]
    public async Task Subscribe_SecondCall_ReturnsExistingSubscription_WithoutSecondCreate()
    {
        var (handler, state) = CreateStub();
        var (service, _) = CreateService(handler);

        var first = await service.SubscribeAsync(UserName, "eshop-pro");
        var second = await service.SubscribeAsync(UserName, "eshop-pro");

        Assert.AreEqual(1, handler.CountRequests(HttpMethod.Post, "/customers.json"),
            "The customer must be created exactly once.");
        Assert.AreEqual(1, handler.CountRequests(HttpMethod.Post, "/subscriptions.json"),
            "The subscription must be created exactly once.");
        Assert.IsNotNull(first.Id);
        Assert.AreEqual(first.Id, second.Id, "The second call returns the existing subscription.");
        Assert.AreEqual("eshop-pro", second.PlanHandle);
        Assert.AreEqual("Pro Plan", second.PlanName);
        Assert.AreEqual("active", second.State);
        Assert.AreEqual(29900, second.PriceInCents);
        Assert.IsNotNull(second.NextBillingAt, "Next billing date (current_period_ends_at) is confirmed back.");
    }

    /// <summary>
    /// The double-click, concurrently: two independent request scopes race over the same
    /// in-memory claim store. The primary key refuses the second claim (DbUpdateException), and
    /// exactly one customer create and one subscription create reach the provider.
    /// </summary>
    [TestMethod]
    public async Task Subscribe_ConcurrentDoubleSubmit_OnlyOneProviderCreate()
    {
        var (handler, _) = CreateStub();

        // One client over the stub, two request scopes over the same in-memory database.
        var client = CreateClient(handler);
        var sharedOptions = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase("claims-concurrent-" + Guid.NewGuid())
            .Options;
        var contextA = new CatalogContext(sharedOptions);
        var contextB = new CatalogContext(sharedOptions);
        var userManager = CreateUserManager();
        var settings = CreateSettings();

        var serviceA = new MaxioSubscriptionService(client, contextA, userManager, settings, NullLogger<MaxioSubscriptionService>.Instance);
        var serviceB = new MaxioSubscriptionService(client, contextB, userManager, settings, NullLogger<MaxioSubscriptionService>.Instance);

        var taskA = serviceA.SubscribeAsync(UserName, "eshop-pro");
        var taskB = serviceB.SubscribeAsync(UserName, "eshop-pro");
        var results = await Task.WhenAll(taskA, taskB);

        Assert.AreEqual(1, handler.CountRequests(HttpMethod.Post, "/customers.json"),
            "The claim store must refuse the second concurrent customer create.");
        Assert.AreEqual(1, handler.CountRequests(HttpMethod.Post, "/subscriptions.json"),
            "The claim store must refuse the second concurrent subscription create.");
        Assert.IsNotNull(results[0].Id);
        Assert.AreEqual(results[0].Id, results[1].Id, "Both callers receive the same subscription.");
    }

    /// <summary>
    /// The ambiguous write: the provider acted (the subscription exists) but the response was
    /// lost (connection failure). The service settles the outcome in its own catch by re-reading
    /// Maxio with the deterministic reference — the caller gets the subscription, not a failure —
    /// and the POST is never resent (a connection failure on a POST is not retried).
    /// </summary>
    [TestMethod]
    public async Task Subscribe_CreateSubscriptionLosesResponse_SettlesByReferenceReRead()
    {
        var (handler, state) = CreateStub();
        state.LoseSubscriptionCreateResponse = true;
        var (service, context) = CreateService(handler);

        var subscription = await service.SubscribeAsync(UserName, "eshop-pro");

        Assert.AreEqual(1, handler.CountRequests(HttpMethod.Post, "/subscriptions.json"),
            "The create POST must be sent exactly once — never resent on a connection failure.");
        Assert.IsNotNull(subscription.Id);
        Assert.AreEqual("active", subscription.State);

        var claim = await context.MaxioSubscriptionClaims.AsNoTracking().SingleAsync();
        Assert.AreEqual(subscription.Id, claim.MaxioSubscriptionId,
            "The settled subscription id is recorded on the claim row.");
    }

    /// <summary>
    /// The ambiguous write on the customer leg: the provider acted (the customer exists) but the
    /// response was lost (connection failure). The service settles the outcome in its own catch by
    /// re-reading Maxio with the deterministic reference, records the customer on the claim row,
    /// and proceeds to the subscription leg — the caller gets a subscription, not a failure.
    /// </summary>
    [TestMethod]
    public async Task Subscribe_CreateCustomerLosesResponse_SettlesByReferenceReRead()
    {
        var (handler, state) = CreateStub();
        state.LoseCustomerCreateResponse = true;
        var (service, context) = CreateService(handler);

        var subscription = await service.SubscribeAsync(UserName, "eshop-pro");

        Assert.AreEqual(1, handler.CountRequests(HttpMethod.Post, "/customers.json"),
            "The customer create POST must be sent exactly once — never resent on a connection failure.");
        Assert.IsNotNull(subscription.Id);

        var customerClaim = await context.MaxioCustomerClaims.AsNoTracking().SingleAsync();
        Assert.AreEqual(state.CustomerId, customerClaim.MaxioCustomerId,
            "The settled customer id is recorded on the claim row.");
    }

    // ============================== Plumbing ==============================

    private static (StubHandler Handler, StubState State) CreateStub()
    {
        var state = new StubState();
        var handler = new StubHandler(request => Respond(state, request));
        return (handler, state);
    }

    private static HttpResponseMessage Respond(StubState state, HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;

        if (request.Method == HttpMethod.Get && path.EndsWith("/product_families.json"))
        {
            return Json(HttpStatusCode.OK, FamilyJson);
        }

        if (request.Method == HttpMethod.Get && path.Contains("/products.json"))
        {
            return Json(HttpStatusCode.OK, PlansJson);
        }

        if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
        {
            return state.CustomerId is int customerId
                ? Json(HttpStatusCode.OK, CustomerJson(customerId))
                : Json(HttpStatusCode.NotFound, string.Empty);
        }

        if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
        {
            state.CustomerId ??= 101;   // the provider processes the write...
            if (state.LoseCustomerCreateResponse)
            {
                // ...but the response is lost — the ambiguous-outcome shape.
                throw new HttpRequestException("connection reset after the provider acted");
            }

            return Json(HttpStatusCode.OK, CustomerJson(state.CustomerId.Value));
        }

        if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json"))
        {
            return state.SubscriptionId is int subscriptionId
                ? Json(HttpStatusCode.OK, SubscriptionJson(subscriptionId))
                : Json(HttpStatusCode.NotFound, string.Empty);
        }

        if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
        {
            state.SubscriptionId ??= 202;   // the provider processes the write...
            if (state.LoseSubscriptionCreateResponse)
            {
                // ...but the response is lost — the ambiguous-outcome shape.
                throw new HttpRequestException("connection reset after the provider acted");
            }

            return Json(HttpStatusCode.OK, SubscriptionJson(state.SubscriptionId.Value));
        }

        if (request.Method == HttpMethod.Get && path.Contains("/subscriptions.json"))
        {
            // ListCustomerSubscriptions
            return state.SubscriptionId is int listedId
                ? Json(HttpStatusCode.OK, "[" + SubscriptionJson(listedId) + "]")
                : Json(HttpStatusCode.OK, "[]");
        }

        return Json(HttpStatusCode.NotFound, string.Empty);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static MaxioAdvancedBillingClient CreateClient(StubHandler handler) =>
        new(new HttpClient(handler), new MaxioAdvancedBillingClientOptions
        {
            // Every credential the operations require, even against the stub — an unset
            // credential throws AuthSchemeException before the stub sees the request.
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Timeout = TimeSpan.FromSeconds(5)
        });

    private static (MaxioSubscriptionService Service, CatalogContext Context) CreateService(StubHandler handler)
    {
        var context = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase("claims-" + Guid.NewGuid())
            .Options);

        var service = new MaxioSubscriptionService(
            CreateClient(handler),
            context,
            CreateUserManager(),
            CreateSettings(),
            NullLogger<MaxioSubscriptionService>.Instance);

        return (service, context);
    }

    private static MaxioSettings CreateSettings() => new()
    {
        ApiKey = "test-key",
        Subdomain = "test-site",
        ProductFamilyHandle = "eshop-subscribe"
    };

    private static UserManager<ApplicationUser> CreateUserManager()
    {
        // An empty identity store is enough: the service falls back to the userName when the
        // account cannot be resolved, and these tests exercise the billing legs.
        var context = new AppIdentityDbContext(new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseInMemoryDatabase("identity-" + Guid.NewGuid())
            .Options);

        // The .NET 8 consolidated UserManager constructor (store, options, hasher, validators,
        // normalizer, describer, services, logger).
        return new UserManager<ApplicationUser>(
            new UserStore<ApplicationUser>(context),
            Options.Create(new IdentityOptions()),
            new PasswordHasher<ApplicationUser>(),
            Array.Empty<IUserValidator<ApplicationUser>>(),
            Array.Empty<IPasswordValidator<ApplicationUser>>(),
            new UpperInvariantLookupNormalizer(),
            new IdentityErrorDescriber(),
            new ServiceCollection().BuildServiceProvider(),
            NullLogger<UserManager<ApplicationUser>>.Instance);
    }
}