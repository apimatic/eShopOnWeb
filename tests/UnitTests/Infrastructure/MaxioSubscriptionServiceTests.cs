using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure;

/// <summary>
/// Tests for <see cref="MaxioSubscriptionService"/> driving the SDK through its HttpClient seam
/// (StubHandler) over a real in-memory CatalogContext (the claim store this codebase uses).
///
/// The test client disables SDK retries (RetryOptions.Disabled) to keep tests fast and sends
/// deterministic — production keeps the SDK retry defaults (GET retried, POST not).
/// </summary>
public class MaxioSubscriptionServiceTests
{
    private const string User = "demouser@microsoft.com";
    private const string PlanHandle = "eshop-pro";
    private const string FamilyHandle = "test-family";
    private const int FamilyId = 3023074;
    private const int CustomerId = 123;
    private const int SubscriptionId = 456;
    private const long PriceInCents = 29900;
    private const string NextBillingAt = "2027-01-23T00:00:00+00:00";

    private static string UserKey => MaxioSubscriptionService.DeriveUserKey(User);
    private static string SubscriptionReference => $"{UserKey}-{PlanHandle}";

    // ─────────────────────────── happy path ───────────────────────────

    [Fact]
    public async Task SubscribeAsync_CreatesCustomerThenSubscription_ConfirmsPlanPriceStateAndNextBilling()
    {
        var stub = new StubHandler(RouteHappyPath());
        var (service, context) = CreateService(stub);

        var result = await service.SubscribeAsync(User, PlanHandle);

        Assert.False(result.AlreadyExisted);
        Assert.Equal(SubscriptionId, result.Subscription.Id);
        Assert.Equal("active", result.Subscription.State);
        Assert.Equal(PriceInCents, result.Subscription.PriceInCents);
        Assert.Equal(PlanHandle, result.Subscription.PlanHandle);
        Assert.Equal("Pro Plan", result.Subscription.PlanName);
        Assert.Equal(DateTimeOffset.Parse(NextBillingAt), result.Subscription.NextBillingAt);
        Assert.Equal(SubscriptionReference, result.Subscription.Reference);

        // Exactly one customer write and one subscription write.
        Assert.Equal(1, stub.CountRequests(HttpMethod.Post.Method, "/customers.json"));
        Assert.Equal(1, stub.CountRequests(HttpMethod.Post.Method, "/subscriptions.json"));

        // The customer write carries the deterministic reference; the subscription write carries
        // the product handle, the customer id, and the reconciliation reference.
        var customerBody = LastBodyFor(stub, "/customers.json");
        Assert.NotNull(customerBody);
        Assert.Contains(UserKey, customerBody);
        Assert.Contains("\"reference\"", customerBody);

        var subscriptionBody = LastBodyFor(stub, "/subscriptions.json");
        Assert.NotNull(subscriptionBody);
        Assert.Contains(PlanHandle, subscriptionBody);
        Assert.Contains(SubscriptionReference, subscriptionBody);
        Assert.Contains("\"customer_id\"", subscriptionBody);
        // Invoiced collection: the offered plans require no payment method, so the write must not
        // ask Chargify to auto-charge a (nonexistent) card at creation.
        Assert.Contains("\"payment_collection_method\":\"remittance\"", subscriptionBody);

        // The claim settled: Succeeded with the subscription id recorded.
        var claim = await context.SubscriptionClaims.AsNoTracking().SingleAsync();
        Assert.Equal(UserKey, claim.UserKey);
        Assert.Equal(PlanHandle, claim.ProductHandle);
        Assert.Equal(SubscriptionClaimStatus.Succeeded, claim.Status);
        Assert.Equal(SubscriptionId, claim.SubscriptionId);
    }

    [Fact]
    public async Task SubscribeAsync_ExistingCustomer_IsReusedNotRecreated()
    {
        var stub = new StubHandler(RouteHappyPath(customerExists: true));
        var (service, _) = CreateService(stub);

        var result = await service.SubscribeAsync(User, PlanHandle);

        Assert.Equal(0, stub.CountRequests(HttpMethod.Post.Method, "/customers.json"));
        Assert.Equal(1, stub.CountRequests(HttpMethod.Post.Method, "/subscriptions.json"));
        Assert.False(result.AlreadyExisted);
    }

    [Fact]
    public async Task SubscribeAsync_UnknownPlanHandle_IsRejectedAndClaimReleased()
    {
        // CROSS-OPERATION INVARIANT 1: only handles the family's product list offers are subscribable.
        var stub = new StubHandler(RouteHappyPath());
        var (service, context) = CreateService(stub);

        var ex = await Assert.ThrowsAsync<SubscriptionProviderException>(
            () => service.SubscribeAsync(User, "not-a-plan"));

        Assert.Equal(400, ex.ProviderStatusCode);
        Assert.Equal(0, stub.CountRequests(HttpMethod.Post.Method, "/subscriptions.json"));
        Assert.Empty(await context.SubscriptionClaims.AsNoTracking().ToListAsync());   // claim released
    }

    // ─────────────────────────── idempotency / claims ───────────────────────────

    [Fact]
    public async Task SubscribeAsync_ConcurrentClaimInFlight_IsRefusedBeforeReachingTheProvider()
    {
        // Two requests (two scopes → two contexts) racing on the same (user, plan). The first
        // holds an InFlight claim in the shared store; the second is refused by the store's key.
        var dbName = "claims-" + Guid.NewGuid();
        var seedContext = NewContext(dbName);
        SeedClaim(seedContext, UserKey, PlanHandle, SubscriptionClaimStatus.InFlight);

        var stub = new StubHandler(_ => throw new InvalidOperationException("No Maxio call was expected."));
        var (service, _) = CreateService(stub, dbName);

        await Assert.ThrowsAsync<DuplicateException>(() => service.SubscribeAsync(User, PlanHandle));

        Assert.Empty(stub.Requests);
    }

    [Fact]
    public async Task SubscribeAsync_ReplayAfterSuccess_ReturnsExistingSubscriptionWithoutASecondWrite()
    {
        var dbName = "claims-" + Guid.NewGuid();
        var stub = new StubHandler(RouteHappyPath());

        var (service1, _) = CreateService(stub, dbName);
        var first = await service1.SubscribeAsync(User, PlanHandle);
        Assert.False(first.AlreadyExisted);

        // A second request (new scope/service, same store) for the same user and plan.
        var (service2, _) = CreateService(stub, dbName);
        var second = await service2.SubscribeAsync(User, PlanHandle);

        Assert.True(second.AlreadyExisted);
        Assert.Equal(SubscriptionId, second.Subscription.Id);
        Assert.Equal(1, stub.CountRequests(HttpMethod.Post.Method, "/customers.json"));
        Assert.Equal(1, stub.CountRequests(HttpMethod.Post.Method, "/subscriptions.json"));
        Assert.Equal(1, stub.CountRequests(HttpMethod.Get.Method, "/subscriptions/lookup.json"));
    }

    [Fact]
    public async Task SubscribeAsync_DifferentPlanForSameUser_IsNotRefusedByTheClaim()
    {
        // Two claims for the same user on different plans both pass the claim store (the plan's
        // cross-plan race note): the second subscribe proceeds to the provider.
        var stub = new StubHandler(RouteHappyPath());
        var (service, context) = CreateService(stub);
        SeedClaim(context, UserKey, "basic-plan", SubscriptionClaimStatus.Succeeded, subscriptionId: 999);

        var result = await service.SubscribeAsync(User, PlanHandle);

        Assert.False(result.AlreadyExisted);
        Assert.Equal(1, stub.CountRequests(HttpMethod.Post.Method, "/subscriptions.json"));
    }

    [Fact]
    public async Task ClaimStore_InMemoryProviderRefusesDuplicateCompositeKey()
    {
        // The claim store's refusal mechanism: the composite PRIMARY KEY rejects the second claim,
        // even on the in-memory provider this run configuration uses. The in-memory store surfaces
        // the refusal as a raw ArgumentException from its dictionary (SQL Server would surface a
        // DbUpdateException) — either is a duplicate-key rejection the service treats as a conflict.
        var dbName = "claims-" + Guid.NewGuid();
        var context1 = NewContext(dbName);
        var context2 = NewContext(dbName);

        context1.SubscriptionClaims.Add(NewClaim("uk-1", "plan-a"));
        await context1.SaveChangesAsync();

        context2.SubscriptionClaims.Add(NewClaim("uk-1", "plan-a"));
        var ex = await Record.ExceptionAsync(() => context2.SaveChangesAsync());
        Assert.NotNull(ex);
        Assert.True(
            ex is DbUpdateException ||
            (ex is ArgumentException argEx && argEx.Message.Contains("already been added", StringComparison.OrdinalIgnoreCase)),
            $"Expected a duplicate-key refusal, got {ex?.GetType().Name}: {ex?.Message}");

        // A different plan for the same user is a distinct claim and is accepted.
        context2.ChangeTracker.Clear();
        context2.SubscriptionClaims.Add(NewClaim("uk-1", "plan-b"));
        await context2.SaveChangesAsync();
    }

    // ─────────────────────────── unknown outcomes ───────────────────────────

    [Fact]
    public async Task SubscribeAsync_SubscriptionWriteConnectionFailure_ReconcilesViaFindSubscription()
    {
        // UNKNOWN OUTCOMES: the connection failed after the write may have landed — the handler
        // re-reads by the write's reference instead of reporting a bare failure or resending.
        var stub = new StubHandler(RouteHappyPath(connectionFailOnSubscribe: true, reconcileFound: true));
        var (service, context) = CreateService(stub);

        var result = await service.SubscribeAsync(User, PlanHandle);

        Assert.True(result.AlreadyExisted);   // settled against what the provider holds
        Assert.Equal(SubscriptionId, result.Subscription.Id);
        Assert.Equal(1, stub.CountRequests(HttpMethod.Post.Method, "/subscriptions.json"));   // no resend
        Assert.Equal(1, stub.CountRequests(HttpMethod.Get.Method, "/subscriptions/lookup.json"));
        var claim = await context.SubscriptionClaims.AsNoTracking().SingleAsync();
        Assert.Equal(SubscriptionClaimStatus.Succeeded, claim.Status);
    }

    [Fact]
    public async Task SubscribeAsync_SubscriptionWriteConnectionFailure_ReconcileNotFound_KeepsClaimUnknown()
    {
        var stub = new StubHandler(RouteHappyPath(connectionFailOnSubscribe: true, reconcileFound: false));
        var (service, context) = CreateService(stub);

        await Assert.ThrowsAsync<SubscriptionOutcomeUnknownException>(
            () => service.SubscribeAsync(User, PlanHandle));

        Assert.Equal(1, stub.CountRequests(HttpMethod.Post.Method, "/subscriptions.json"));
        var claim = await context.SubscriptionClaims.AsNoTracking().SingleAsync();
        Assert.Equal(SubscriptionClaimStatus.Unknown, claim.Status);   // kept — the next attempt settles it
    }

    [Fact]
    public async Task SubscribeAsync_CustomerWriteConnectionFailure_ReReadsByReferenceInsteadOfDuplicating()
    {
        // UNKNOWN OUTCOMES (customer path): the create may have landed — re-read by reference,
        // adopt what the provider holds, and never send a second create.
        var lookupCalls = 0;
        var happyRouter = RouteHappyPath();
        var stub = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var method = request.Method.Method;

            if (method == "GET" && path == "/customers/lookup.json")
            {
                lookupCalls++;
                return lookupCalls == 1
                    ? Json(HttpStatusCode.NotFound, "")          // absent before the create
                    : Json(HttpStatusCode.OK, CustomerJson());   // adopted after the failure
            }

            if (method == "POST" && path == "/customers.json")
            {
                throw new HttpRequestException("connection reset");
            }

            return happyRouter(request);
        });

        var (service, _) = CreateService(stub);
        var result = await service.SubscribeAsync(User, PlanHandle);

        Assert.Equal(1, stub.CountRequests(HttpMethod.Post.Method, "/customers.json"));            // single create attempt
        Assert.Equal(2, stub.CountRequests(HttpMethod.Get.Method, "/customers/lookup.json"));      // pre-read + reconcile re-read
        Assert.Equal(1, stub.CountRequests(HttpMethod.Post.Method, "/subscriptions.json"));
        Assert.Equal(SubscriptionId, result.Subscription.Id);
    }

    // ─────────────────────────── error mapping ───────────────────────────

    [Fact]
    public async Task SubscribeAsync_SubscriptionRejected422_ReleasesClaimAndSurfacesProviderErrors()
    {
        var stub = new StubHandler(RouteHappyPath(subscriptionRejection: true));
        var (service, context) = CreateService(stub);

        var ex = await Assert.ThrowsAsync<SubscriptionProviderException>(
            () => service.SubscribeAsync(User, PlanHandle));

        Assert.Equal(422, ex.ProviderStatusCode);
        Assert.Contains("handle is not valid", ex.Message);
        Assert.Empty(await context.SubscriptionClaims.AsNoTracking().ToListAsync());   // released for a retry
        Assert.Equal(1, stub.CountRequests(HttpMethod.Post.Method, "/subscriptions.json"));
    }

    [Fact]
    public async Task GetAvailablePlansAsync_ProviderError_MapsToProviderExceptionWithStatus()
    {
        // Case B (RawError) path: the status is carried on the exception.
        var stub = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/product_families.json")
            {
                return Json(HttpStatusCode.OK, FamiliesJson());
            }

            return Json(HttpStatusCode.InternalServerError, "");
        });
        var (service, _) = CreateService(stub);

        var ex = await Assert.ThrowsAsync<SubscriptionProviderException>(() => service.GetAvailablePlansAsync());

        Assert.Equal(500, ex.ProviderStatusCode);
    }

    [Fact]
    public async Task GetAvailablePlansAsync_WalksPages_StopsOnShortPage_MapsFields()
    {
        // PAGED READS: a full page (== PerPage) keeps the walk going; a short page ends it.
        var stub = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/product_families.json")
            {
                return Json(HttpStatusCode.OK, FamiliesJson());
            }

            if (path == $"/product_families/{FamilyId}/products.json")
            {
                return request.RequestUri!.Query.Contains("page=1")
                    ? Json(HttpStatusCode.OK, ProductPageJson(count: 200))
                    : Json(HttpStatusCode.OK, ProductPageJson(count: 1, startIndex: 200));
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {path}");
        });
        var (service, _) = CreateService(stub);

        var plans = await service.GetAvailablePlansAsync();

        Assert.Equal(201, plans.Count);
        Assert.Equal(2, stub.CountRequests(HttpMethod.Get.Method, $"/product_families/{FamilyId}/products.json"));
        var pro = plans.Single(p => p.Handle == PlanHandle);
        Assert.Equal("Pro Plan", pro.Name);
        Assert.Equal(PriceInCents, pro.PriceInCents);
        Assert.Equal(1, pro.Interval);
        Assert.Equal("month", pro.IntervalUnit);
    }

    [Fact]
    public async Task GetSubscriptionsAsync_NoCustomerYet_ReturnsEmpty()
    {
        // The router answers only the customer lookup (404) — any subscription-list call would
        // throw inside the handler and fail the test.
        var stub = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/customers/lookup.json")
            {
                return Json(HttpStatusCode.NotFound, "");
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });
        var (service, _) = CreateService(stub);

        var subscriptions = await service.GetSubscriptionsAsync(User);

        Assert.Empty(subscriptions);
        Assert.Equal(1, stub.CountRequests(HttpMethod.Get.Method, "/customers/lookup.json"));
    }

    [Fact]
    public async Task GetSubscriptionsAsync_MapsStateAndPeriodEnds()
    {
        var stub = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/customers/lookup.json")
            {
                return Json(HttpStatusCode.OK, CustomerJson());
            }

            if (path == $"/customers/{CustomerId}/subscriptions.json")
            {
                return Json(HttpStatusCode.OK,
                    "[" + SubscriptionJson(state: "active") + "," + SubscriptionJson(state: "canceled", id: 457) + "]");
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {path}");
        });
        var (service, _) = CreateService(stub);

        var subscriptions = await service.GetSubscriptionsAsync(User);

        Assert.Equal(2, subscriptions.Count);
        Assert.Equal("active", subscriptions[0].State);
        Assert.Equal("canceled", subscriptions[1].State);
        Assert.Equal(DateTimeOffset.Parse(NextBillingAt), subscriptions[0].NextBillingAt);
        Assert.Equal(PlanHandle, subscriptions[0].PlanHandle);
    }

    // ─────────────────────────── fixtures ───────────────────────────

    private static Func<HttpRequestMessage, HttpResponseMessage> RouteHappyPath(
        bool customerExists = false,
        bool connectionFailOnSubscribe = false,
        bool reconcileFound = true,
        bool subscriptionRejection = false)
    {
        return request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var method = request.Method.Method;

            if (method == "GET" && path == "/product_families.json")
            {
                return Json(HttpStatusCode.OK, FamiliesJson());
            }

            if (method == "GET" && path == $"/product_families/{FamilyId}/products.json")
            {
                return Json(HttpStatusCode.OK, ProductPageJson(count: 1));
            }

            if (method == "GET" && path == "/customers/lookup.json")
            {
                return customerExists
                    ? Json(HttpStatusCode.OK, CustomerJson())
                    : Json(HttpStatusCode.NotFound, "");
            }

            if (method == "POST" && path == "/customers.json")
            {
                return Json(HttpStatusCode.Created, CustomerJson());
            }

            if (method == "POST" && path == "/subscriptions.json")
            {
                if (connectionFailOnSubscribe)
                {
                    throw new HttpRequestException("connection reset");
                }

                if (subscriptionRejection)
                {
                    return Json(HttpStatusCode.UnprocessableEntity, """{"errors":["Product handle is not valid"]}""");
                }

                return Json(HttpStatusCode.Created, SubscriptionJson());
            }

            if (method == "GET" && path == "/subscriptions/lookup.json")
            {
                return reconcileFound
                    ? Json(HttpStatusCode.OK, SubscriptionJson())
                    : Json(HttpStatusCode.NotFound, "");
            }

            throw new InvalidOperationException($"Unexpected request: {method} {path}");
        };
    }

    private static string FamiliesJson() =>
        "[{\"product_family\":{\"id\":" + FamilyId + ",\"handle\":\"" + FamilyHandle + "\",\"name\":\"Test Family\"}}]";

    private static string ProductPageJson(int count, int startIndex = 0)
    {
        var items = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var index = startIndex + i;
            var handle = index == 0 ? PlanHandle : "h" + index;
            var name = index == 0 ? "Pro Plan" : "Plan " + index;
            items.Add("{\"product\":{\"id\":" + (7126957 + index) + ",\"name\":\"" + name + "\",\"handle\":\"" + handle
                + "\",\"description\":\"desc\",\"price_in_cents\":" + PriceInCents
                + ",\"interval\":1,\"interval_unit\":\"month\",\"taxable\":false,\"require_credit_card\":false}}");
        }

        return "[" + string.Join(",", items) + "]";
    }

    private static string CustomerJson() =>
        "{\"customer\":{\"id\":" + CustomerId + ",\"reference\":\"" + UserKey + "\",\"email\":\"" + User
        + "\",\"first_name\":\"eShop\",\"last_name\":\"Subscriber\"}}";

    private static string SubscriptionJson(string state = "active", int id = SubscriptionId) =>
        "{\"subscription\":{\"id\":" + id + ",\"state\":\"" + state + "\",\"current_period_ends_at\":\"" + NextBillingAt
        + "\",\"product_price_in_cents\":" + PriceInCents + ",\"reference\":\"" + SubscriptionReference
        + "\",\"product\":{\"id\":7126957,\"name\":\"Pro Plan\",\"handle\":\"" + PlanHandle + "\"}"
        + ",\"customer\":{\"id\":" + CustomerId + "}}}";

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static (MaxioSubscriptionService Service, CatalogContext Context) CreateService(StubHandler stub, string? dbName = null)
    {
        var context = NewContext(dbName ?? "claims-" + Guid.NewGuid());

        // Retries off for deterministic, fast tests; production keeps the SDK defaults (GET
        // retried on transient statuses, POST never resent on transport failure).
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Timeout = TimeSpan.FromSeconds(5),
            Retry = RetryOptions.Disabled()
        };
        var client = new MaxioAdvancedBillingClient(new HttpClient(stub), options);

        var settings = Options.Create(new MaxioSettings
        {
            ApiKey = "test-key",
            Subdomain = "test-site",
            ProductFamilyHandle = FamilyHandle
        });

        var service = new MaxioSubscriptionService(
            client,
            context,
            settings,
            new MemoryCache(new MemoryCacheOptions()),
            NullLogger<MaxioSubscriptionService>.Instance);

        return (service, context);
    }

    private static CatalogContext NewContext(string? dbName = null) =>
        new(new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(dbName ?? "claims-" + Guid.NewGuid())
            .Options);

    private static SubscriptionClaim NewClaim(string userKey, string productHandle) => new()
    {
        UserKey = userKey,
        ProductHandle = productHandle,
        Status = SubscriptionClaimStatus.InFlight,
        CreatedAtUtc = DateTimeOffset.UtcNow
    };

    private static void SeedClaim(CatalogContext context, string userKey, string productHandle, SubscriptionClaimStatus status, int? subscriptionId = null)
    {
        context.SubscriptionClaims.Add(new SubscriptionClaim
        {
            UserKey = userKey,
            ProductHandle = productHandle,
            Status = status,
            SubscriptionId = subscriptionId,
            CreatedAtUtc = DateTimeOffset.UtcNow
        });
        context.SaveChanges();
    }

    private static string? LastBodyFor(StubHandler stub, string absolutePath)
    {
        for (var i = stub.Requests.Count - 1; i >= 0; i--)
        {
            if (stub.Requests[i].RequestUri?.AbsolutePath == absolutePath)
            {
                return stub.Bodies[i];
            }
        }

        return null;
    }
}