using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Tests for the Maxio subscription-billing service through the stub-<see cref="HttpMessageHandler"/>
/// seam — no real network traffic. They cover the duplicate-prevention claims (concurrent and
/// sequential double subscribes), provider refusal + claim release + retry, and the settlement of
/// indeterminate writes by re-reading the deterministic reference (the UNKNOWN OUTCOMES paths).
/// </summary>
[TestClass]
public class MaxioSubscriptionBillingServiceTests
{
    private const string User = "demouser@microsoft.com";
    private const string PlanHandle = "eshop-pro";

    private const string FamilyProductsJson = """
        [{"product":{"id":7126957,"handle":"eshop-pro","name":"Pro Plan","description":"Pro plan for eShopOnWeb","archived_at":null}},
         {"product":{"id":7126958,"handle":"basic-plan","name":"Basic Plan","description":"Basic plan","archived_at":"2026-01-01T00:00:00Z"}}]
        """;

    private const string PricePointsJson = """
        {"price_points":[
          {"id":81001,"handle":"eshop-pro-monthly","name":"Monthly","price_in_cents":29900,"interval":1,"interval_unit":"month","type":"default","archived_at":null},
          {"id":81002,"handle":"eshop-pro-old","name":"Old price","price_in_cents":100,"interval":1,"interval_unit":"month","type":"custom","archived_at":"2026-01-01T00:00:00Z"}]}
        """;

    private static string CustomerJson(int id) =>
        "{\"customer\":{\"id\":" + id.ToString(System.Globalization.CultureInfo.InvariantCulture) +
        ",\"reference\":\"eshop-cust-0123456789abcdef\",\"email\":\"demouser@microsoft.com\"}}";

    private static string SubscriptionJson(int id) =>
        "{\"subscription\":{\"id\":" + id.ToString(System.Globalization.CultureInfo.InvariantCulture) +
        ",\"state\":\"active\",\"reference\":\"eshop-sub-0123456789ab-eshop-pro\",\"product_price_in_cents\":29900," +
        "\"current_period_ends_at\":\"2027-01-22T00:00:00+00:00\",\"created_at\":\"2026-12-22T00:00:00+00:00\"," +
        "\"product\":{\"handle\":\"eshop-pro\",\"name\":\"Pro Plan\"}}}";

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage NotFoundJson() =>
        new(HttpStatusCode.NotFound) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };

    // ============================== Duplicate prevention ==============================

    [TestMethod]
    public async Task ConcurrentDoubleSubscribeCreatesOneCustomerAndOneSubscription()
    {
        var db = CreateDb();
        var handler = new StubHandler((request, callIndex) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (IsFamilyProducts(request, path)) return Json(HttpStatusCode.OK, FamilyProductsJson);
            if (IsCustomerLookup(request, path))
                return callIndex == 0 ? NotFoundJson() : Json(HttpStatusCode.OK, CustomerJson(555));
            if (IsCustomerCreate(request, path)) return Json(HttpStatusCode.OK, CustomerJson(555));
            if (IsSubscriptionLookup(request, path)) return NotFoundJson();
            if (IsSubscriptionCreate(request, path)) return Json(HttpStatusCode.OK, SubscriptionJson(900));
            if (IsSubscriptionRead(request, path)) return Json(HttpStatusCode.OK, SubscriptionJson(900));
            throw new InvalidOperationException($"Unexpected request {request.Method} {path}");
        });
        var service = CreateService(db, handler);

        // A double-click: two requests for the same user+plan in flight together. The per-user gate
        // serializes them and the store claim refuses the second creator — exactly one customer and
        // one subscription may reach the provider.
        var results = await Task.WhenAll(service.SubscribeAsync(User, PlanHandle), service.SubscribeAsync(User, PlanHandle));

        Assert.AreEqual(1, results.Count(r => r.Status == SubscriptionEnrollmentStatus.Created));
        Assert.AreEqual(1, results.Count(r => r.Status == SubscriptionEnrollmentStatus.AlreadyEnrolled));
        Assert.AreEqual(1, handler.Count(HttpMethod.Post, p => p == "/customers.json"));
        Assert.AreEqual(1, handler.Count(HttpMethod.Post, p => p == "/subscriptions.json"));

        // The create bodies carry the app-generated references and the stored customer — never a caller-supplied one.
        using (var doc = JsonDocument.Parse(handler.BodyOf(HttpMethod.Post, p => p == "/customers.json")!))
        {
            var customer = doc.RootElement.GetProperty("customer");
            Assert.AreEqual(User, customer.GetProperty("email").GetString());
            Assert.IsTrue(customer.GetProperty("reference").GetString()!.StartsWith("eshop-cust-"));
        }
        using (var doc = JsonDocument.Parse(handler.BodyOf(HttpMethod.Post, p => p == "/subscriptions.json")!))
        {
            var subscription = doc.RootElement.GetProperty("subscription");
            Assert.AreEqual(PlanHandle, subscription.GetProperty("product_handle").GetString());
            Assert.IsTrue(subscription.GetProperty("customer_reference").GetString()!.StartsWith("eshop-cust-"));
            Assert.IsTrue(subscription.GetProperty("reference").GetString()!.StartsWith("eshop-sub-"));
        }
    }

    [TestMethod]
    public async Task SequentialResubscribeReportsTheExistingSubscription()
    {
        var db = CreateDb();
        var handler = new StubHandler((request, callIndex) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (IsFamilyProducts(request, path)) return Json(HttpStatusCode.OK, FamilyProductsJson);
            if (IsCustomerLookup(request, path))
                return callIndex == 0 ? NotFoundJson() : Json(HttpStatusCode.OK, CustomerJson(555));
            if (IsCustomerCreate(request, path)) return Json(HttpStatusCode.OK, CustomerJson(555));
            if (IsSubscriptionLookup(request, path)) return NotFoundJson();
            if (IsSubscriptionCreate(request, path)) return Json(HttpStatusCode.OK, SubscriptionJson(900));
            if (IsSubscriptionRead(request, path)) return Json(HttpStatusCode.OK, SubscriptionJson(900));
            throw new InvalidOperationException($"Unexpected request {request.Method} {path}");
        });
        var service = CreateService(db, handler);

        var first = await service.SubscribeAsync(User, PlanHandle);
        var second = await service.SubscribeAsync(User, PlanHandle);

        Assert.AreEqual(SubscriptionEnrollmentStatus.Created, first.Status);
        Assert.AreEqual(SubscriptionEnrollmentStatus.AlreadyEnrolled, second.Status);
        Assert.AreEqual(900, second.Subscription!.Id!.Value);
        Assert.AreEqual(1, handler.Count(HttpMethod.Post, p => p == "/customers.json"));
        Assert.AreEqual(1, handler.Count(HttpMethod.Post, p => p == "/subscriptions.json"));
    }

    [TestMethod]
    public async Task UnknownPlanIsRejectedBeforeAnyClaimOrProviderWrite()
    {
        var db = CreateDb();
        var handler = new StubHandler((request, callIndex) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (IsFamilyProducts(request, path)) return Json(HttpStatusCode.OK, FamilyProductsJson);
            throw new InvalidOperationException($"Unexpected request {request.Method} {path}");
        });
        var service = CreateService(db, handler);

        // CROSS-OPERATION INVARIANT: a handle that is not a product of the configured family is not
        // a plan this application offers — rejected before any claim or provider write.
        var unknown = await service.SubscribeAsync(User, "not-a-plan");
        Assert.AreEqual(SubscriptionEnrollmentStatus.InvalidPlan, unknown.Status);

        var missing = await service.SubscribeAsync(User, null);
        Assert.AreEqual(SubscriptionEnrollmentStatus.InvalidPlan, missing.Status);

        Assert.AreEqual(0, handler.Count(HttpMethod.Post, _ => true));
        Assert.IsFalse(await db.UserBillingProfiles.AnyAsync());
        Assert.IsFalse(await db.SubscriptionClaims.AnyAsync());
    }

    [TestMethod]
    public async Task ProviderRefusalReleasesTheClaimAndAllowsARetry()
    {
        var db = CreateDb();
        var rejectNextSubscriptionCreate = true;
        var handler = new StubHandler((request, callIndex) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (IsFamilyProducts(request, path)) return Json(HttpStatusCode.OK, FamilyProductsJson);
            if (IsCustomerLookup(request, path))
                return callIndex == 0 ? NotFoundJson() : Json(HttpStatusCode.OK, CustomerJson(555));
            if (IsCustomerCreate(request, path)) return Json(HttpStatusCode.OK, CustomerJson(555));
            if (IsSubscriptionLookup(request, path)) return NotFoundJson();
            if (IsSubscriptionCreate(request, path))
            {
                if (rejectNextSubscriptionCreate)
                {
                    rejectNextSubscriptionCreate = false;
                    return Json(HttpStatusCode.UnprocessableEntity, """{"errors":["product_handle is not subscribable"]}""");
                }
                return Json(HttpStatusCode.OK, SubscriptionJson(900));
            }
            throw new InvalidOperationException($"Unexpected request {request.Method} {path}");
        });
        var service = CreateService(db, handler);

        var refused = await service.SubscribeAsync(User, PlanHandle);
        Assert.AreEqual(SubscriptionEnrollmentStatus.Failed, refused.Status);
        Assert.AreEqual(422, refused.ProviderStatusCode);
        Assert.IsTrue(refused.Message!.Contains("not subscribable"));

        // The provider refused the call → the claim is released so a corrected retry can proceed.
        Assert.IsFalse(await db.SubscriptionClaims.AnyAsync());

        var retried = await service.SubscribeAsync(User, PlanHandle);
        Assert.AreEqual(SubscriptionEnrollmentStatus.Created, retried.Status);
        Assert.AreEqual(2, handler.Count(HttpMethod.Post, p => p == "/subscriptions.json"));

        var claim = await db.SubscriptionClaims.SingleAsync(c => c.UserId == User);
        Assert.AreEqual(SubscriptionClaimStatus.Active, claim.Status);
        Assert.AreEqual(900, claim.MaxioSubscriptionId!.Value);
    }

    [TestMethod]
    public async Task AClaimHeldByAnotherRequestReportsInProgressWithoutCallingTheProvider()
    {
        var db = CreateDb();
        // Simulate a claim held elsewhere (fresh, unsettled): the deterministic reference lets us
        // re-read provider state; a miss plus a fresh claim means someone else is settling it.
        db.SubscriptionClaims.Add(new SubscriptionClaim($"{User}:{PlanHandle}", User, PlanHandle, "eshop-sub-held"));
        await db.SaveChangesAsync();

        var handler = new StubHandler((request, callIndex) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (IsFamilyProducts(request, path)) return Json(HttpStatusCode.OK, FamilyProductsJson);
            if (IsCustomerLookup(request, path)) return Json(HttpStatusCode.OK, CustomerJson(555));
            if (IsSubscriptionLookup(request, path)) return NotFoundJson();
            throw new InvalidOperationException($"Unexpected request {request.Method} {path}");
        });
        var service = CreateService(db, handler);

        var result = await service.SubscribeAsync(User, PlanHandle);

        Assert.AreEqual(SubscriptionEnrollmentStatus.InProgress, result.Status);
        Assert.AreEqual(0, handler.Count(HttpMethod.Post, _ => true));
    }

    // ============================== Unknown-outcome settlement ==============================

    [TestMethod]
    public async Task IndeterminateCustomerCreateIsSettledByReReadingTheReference()
    {
        var db = CreateDb();
        var handler = new StubHandler((request, callIndex) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (IsFamilyProducts(request, path)) return Json(HttpStatusCode.OK, FamilyProductsJson);
            if (IsCustomerLookup(request, path))
            {
                // Lookup #0: pre-check (absent). The create below then fails on the connection;
                // the reconciliation re-read (lookup #1) finds the customer — it did land.
                return callIndex == 0 ? NotFoundJson() : Json(HttpStatusCode.OK, CustomerJson(555));
            }
            if (IsCustomerCreate(request, path)) throw new HttpRequestException("simulated connection reset");
            if (IsSubscriptionLookup(request, path)) return NotFoundJson();
            if (IsSubscriptionCreate(request, path)) return Json(HttpStatusCode.OK, SubscriptionJson(900));
            throw new InvalidOperationException($"Unexpected request {request.Method} {path}");
        });
        var service = CreateService(db, handler);

        var result = await service.SubscribeAsync(User, PlanHandle);

        // The write's outcome is settled in the failing call's own catch: adopted, not reported as a failure.
        Assert.AreEqual(SubscriptionEnrollmentStatus.Created, result.Status);
        Assert.AreEqual(900, result.Subscription!.Id!.Value);
        Assert.AreEqual(1, handler.Count(HttpMethod.Post, p => p == "/customers.json")); // never resent
        Assert.AreEqual(2, handler.Count(HttpMethod.Get, p => p == "/customers/lookup.json")); // pre-check + reconciliation

        var profile = await db.UserBillingProfiles.SingleAsync(p => p.UserId == User);
        Assert.AreEqual(SubscriptionClaimStatus.Active, profile.Status);
        Assert.AreEqual(555, profile.MaxioCustomerId!.Value);
    }

    [TestMethod]
    public async Task IndeterminateSubscriptionCreateIsSettledByReReadingTheReference()
    {
        var db = CreateDb();
        var handler = new StubHandler((request, callIndex) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (IsFamilyProducts(request, path)) return Json(HttpStatusCode.OK, FamilyProductsJson);
            if (IsCustomerLookup(request, path)) return callIndex == 0 ? NotFoundJson() : Json(HttpStatusCode.OK, CustomerJson(555));
            if (IsCustomerCreate(request, path)) return Json(HttpStatusCode.OK, CustomerJson(555));
            if (IsSubscriptionLookup(request, path))
            {
                // Lookup #0: pre-create check (absent). The create fails on the connection; the
                // reconciliation re-read (lookup #1) finds the subscription — it did land.
                return callIndex == 0 ? NotFoundJson() : Json(HttpStatusCode.OK, SubscriptionJson(901));
            }
            if (IsSubscriptionCreate(request, path)) throw new HttpRequestException("simulated connection reset");
            throw new InvalidOperationException($"Unexpected request {request.Method} {path}");
        });
        var service = CreateService(db, handler);

        var result = await service.SubscribeAsync(User, PlanHandle);

        Assert.AreEqual(SubscriptionEnrollmentStatus.AlreadyEnrolled, result.Status);
        Assert.AreEqual(901, result.Subscription!.Id!.Value);
        Assert.IsNotNull(result.Message); // explains that the enrollment was reconciled
        Assert.AreEqual(1, handler.Count(HttpMethod.Post, p => p == "/subscriptions.json")); // never resent
        Assert.AreEqual(2, handler.Count(HttpMethod.Get, p => p == "/subscriptions/lookup.json"));

        var claim = await db.SubscriptionClaims.SingleAsync(c => c.UserId == User);
        Assert.AreEqual(SubscriptionClaimStatus.Active, claim.Status);
        Assert.AreEqual(901, claim.MaxioSubscriptionId!.Value);
    }

    // ============================== Plan listing & my-subscriptions ==============================

    [TestMethod]
    public async Task PlanListingReturnsFamilyProductsAndTheirActivePricePoints()
    {
        var db = CreateDb();
        var handler = new StubHandler((request, callIndex) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (IsFamilyProducts(request, path)) return Json(HttpStatusCode.OK, FamilyProductsJson);
            if (IsPricePoints(request, path)) return Json(HttpStatusCode.OK, PricePointsJson);
            throw new InvalidOperationException($"Unexpected request {request.Method} {path}");
        });
        var service = CreateService(db, handler);

        var plans = await service.GetAvailablePlansAsync();

        // The archived product (basic-plan) is not offered; the archived price point is not subscribable.
        Assert.AreEqual(1, plans.Count);
        Assert.AreEqual(PlanHandle, plans[0].Handle);
        Assert.AreEqual(7126957, plans[0].ProductId!.Value);
        Assert.AreEqual(1, plans[0].PricePoints.Count);
        Assert.AreEqual(29900, plans[0].PricePoints[0].PriceInCents!.Value);
        Assert.AreEqual("month", plans[0].PricePoints[0].IntervalUnit);

        // The family is addressed by its stable handle, not by a numeric id (the colon arrives
        // percent-encoded in the path — decode before asserting).
        var familyRequest = handler.Requests.First(r => IsFamilyProducts(r, r.RequestUri!.AbsolutePath));
        StringAssert.Contains(Uri.UnescapeDataString(familyRequest.RequestUri!.AbsolutePath), "handle:test-family");
    }

    [TestMethod]
    public async Task MySubscriptionsListsTheProvidersStateAndRelinksALostProfile()
    {
        var db = CreateDb();
        var handler = new StubHandler((request, callIndex) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (IsFamilyProducts(request, path)) return Json(HttpStatusCode.OK, FamilyProductsJson);
            if (IsCustomerLookup(request, path)) return Json(HttpStatusCode.OK, CustomerJson(555)); // relink: customer exists
            if (IsCustomerCreate(request, path)) throw new InvalidOperationException("Must not create a customer when the reference already exists");
            if (IsSubscriptionLookup(request, path)) return NotFoundJson();
            if (IsSubscriptionCreate(request, path)) return Json(HttpStatusCode.OK, SubscriptionJson(900));
            if (IsCustomerSubscriptions(request, path)) return Json(HttpStatusCode.OK, "[" + SubscriptionJson(900) + "]");
            throw new InvalidOperationException($"Unexpected request {request.Method} {path}");
        });
        var service = CreateService(db, handler);

        var enrolled = await service.SubscribeAsync(User, PlanHandle);
        Assert.AreEqual(SubscriptionEnrollmentStatus.Created, enrolled.Status);

        var mine = await service.GetMySubscriptionsAsync(User);
        Assert.AreEqual(1, mine.Count);
        Assert.AreEqual(900, mine[0].Id!.Value);
        Assert.AreEqual("active", mine[0].State);
        Assert.AreEqual(29900, mine[0].ProductPriceInCents!.Value);
        Assert.IsNotNull(mine[0].CurrentPeriodEndsAt);
    }

    [TestMethod]
    public async Task MySubscriptionsWithoutACustomerIsEmptyAndRelinksFromTheProvider()
    {
        var db = CreateDb();
        // No local profile at all (e.g. after an in-memory restart): the deterministic reference
        // re-links the customer that already exists at the provider.
        var handler = new StubHandler((request, callIndex) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (IsCustomerLookup(request, path)) return Json(HttpStatusCode.OK, CustomerJson(555));
            if (IsCustomerSubscriptions(request, path)) return Json(HttpStatusCode.OK, "[" + SubscriptionJson(902) + "]");
            throw new InvalidOperationException($"Unexpected request {request.Method} {path}");
        });
        var service = CreateService(db, handler);

        var mine = await service.GetMySubscriptionsAsync(User);

        Assert.AreEqual(1, mine.Count);
        Assert.AreEqual(902, mine[0].Id!.Value);
        var profile = await db.UserBillingProfiles.SingleAsync(p => p.UserId == User);
        Assert.AreEqual(SubscriptionClaimStatus.Active, profile.Status);
        Assert.AreEqual(555, profile.MaxioCustomerId!.Value);
    }

    // ============================== Infrastructure ==============================

    private static CatalogContext CreateDb() =>
        new(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase($"billing-tests-{Guid.NewGuid()}").Options);

    private static MaxioSubscriptionBillingService CreateService(CatalogContext db, StubHandler handler)
    {
        var httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Retry = RetryOptions.Disabled(),
            Timeout = TimeSpan.FromSeconds(5),
        };
        options.Server.Production.Us.BaseUrl = "https://sandbox.stub.test";
        var client = new MaxioAdvancedBillingClient(httpClient, options);
        var maxioOptions = new MaxioOptions { ProductFamilyHandle = "test-family" };
        return new MaxioSubscriptionBillingService(client, maxioOptions, db, NullLogger<MaxioSubscriptionBillingService>.Instance);
    }

    private static bool IsFamilyProducts(HttpRequestMessage r, string path) =>
        r.Method == HttpMethod.Get && path.StartsWith("/product_families/") && path.EndsWith("/products.json");

    private static bool IsPricePoints(HttpRequestMessage r, string path) =>
        r.Method == HttpMethod.Get && path.EndsWith("/price_points.json");

    private static bool IsCustomerLookup(HttpRequestMessage r, string path) =>
        r.Method == HttpMethod.Get && path == "/customers/lookup.json";

    private static bool IsCustomerCreate(HttpRequestMessage r, string path) =>
        r.Method == HttpMethod.Post && path == "/customers.json";

    private static bool IsCustomerSubscriptions(HttpRequestMessage r, string path) =>
        r.Method == HttpMethod.Get && path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json");

    private static bool IsSubscriptionLookup(HttpRequestMessage r, string path) =>
        r.Method == HttpMethod.Get && path == "/subscriptions/lookup.json";

    private static bool IsSubscriptionCreate(HttpRequestMessage r, string path) =>
        r.Method == HttpMethod.Post && path == "/subscriptions.json";

    private static bool IsSubscriptionRead(HttpRequestMessage r, string path) =>
        r.Method == HttpMethod.Get && path.StartsWith("/subscriptions/") && path != "/subscriptions/lookup.json";

    /// <summary>
    /// Stub HTTP seam (per the plugin's testing guidance): captures every request and its body while
    /// still readable, and answers through a per-test responder that receives the zero-based call
    /// index for the request's exact method+path (so a test can answer a first lookup differently
    /// from a reconciliation re-read).
    /// </summary>
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, int, HttpResponseMessage> _responder;

        public List<HttpRequestMessage> Requests { get; } = new();
        public List<string?> Bodies { get; } = new();

        public StubHandler(Func<HttpRequestMessage, int, HttpResponseMessage> responder) => _responder = responder;

        public int Count(HttpMethod method, Func<string, bool> pathMatch) =>
            Requests.Count(r => r.Method == method && pathMatch(r.RequestUri?.AbsolutePath ?? string.Empty));

        public string? BodyOf(HttpMethod method, Func<string, bool> pathMatch)
        {
            var index = Requests.FindIndex(r => r.Method == method && pathMatch(r.RequestUri?.AbsolutePath ?? string.Empty));
            return index < 0 ? null : Bodies[index];
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            int callIndex;
            lock (Requests)
            {
                Requests.Add(request);
                // Buffer the body NOW — the SDK disposes request content after each attempt.
                Bodies.Add(request.Content is null ? null : request.Content.ReadAsStringAsync().GetAwaiter().GetResult());
                callIndex = Requests.Count(r => r.Method == request.Method && (r.RequestUri?.AbsolutePath ?? string.Empty) == (request.RequestUri?.AbsolutePath ?? string.Empty)) - 1;
            }

            var response = _responder(request, callIndex);
            response.RequestMessage = request; // real HttpClient sets this; retry predicates may read it
            return Task.FromResult(response);
        }
    }
}