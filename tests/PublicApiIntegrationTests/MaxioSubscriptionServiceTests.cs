using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

/// <summary>
/// Tests for the Maxio subscription integration at the SDK seam: an HttpClient backed by a
/// stub handler, so no real network calls happen. Covers the two UNKNOWN OUTCOMES rows
/// (connection failure on each write, settled by re-read), the duplicate-claim refusals,
/// idempotent subscribe, plan validation and the plans walk.
/// </summary>
[TestClass]
public class MaxioSubscriptionServiceTests
{
    private const string Username = "demouser@microsoft.com";
    private const string CustomerReference = "eshop-demouser-microsoft-com";
    private const string SubscriptionReference = "eshop-demouser-microsoft-com-eshop-pro";

    private const string PlansJson = """
        [
          { "product": { "id": 1, "handle": "eshop-pro", "name": "Pro Plan", "price_in_cents": 29900,
                          "interval": 1, "interval_unit": "month", "require_credit_card": false, "taxable": false } },
          { "product": { "id": 2, "handle": "basic-plan", "name": "Basic Plan", "price_in_cents": 2900,
                          "interval": 1, "interval_unit": "month", "require_credit_card": false, "taxable": false } }
        ]
        """;

    private static string CustomerJson(int id) =>
        $$"""{ "customer": { "id": {{id}}, "reference": "{{CustomerReference}}", "email": "{{Username}}" } }""";

    private static string SubscriptionJson(int id) =>
        $$"""
        { "subscription": { "id": {{id}}, "state": "active", "reference": "{{SubscriptionReference}}",
            "product": { "handle": "eshop-pro", "name": "Pro Plan" }, "product_price_in_cents": 29900,
            "current_period_ends_at": "2027-01-22T00:00:00+00:00", "created_at": "2026-12-22T00:00:00+00:00" } }
        """;

    // ───────────────────────────────────────────── Tests

    [TestMethod]
    public async Task Subscribe_SettlesUnknownCustomerCreation_ByReRead()
    {
        // UNKNOWN OUTCOMES row 1: the connection fails on the POST /customers.json attempt;
        // the subsequent GET lookup by reference succeeds. The endpoint must return the
        // re-read customer (not a failure) and the claim row must hold the re-read id.
        var customerLookups = 0;
        var (service, db, handler) = CreateService(request =>
        {
            if (IsPlansWalk(request)) return Json(HttpStatusCode.OK, PlansJson);
            if (IsCustomerLookup(request))
            {
                return ++customerLookups == 1
                    ? NotFound()                                  // absent before the create
                    : Json(HttpStatusCode.OK, CustomerJson(42));   // found on the settlement re-read
            }
            if (IsCustomerCreate(request)) throw new HttpRequestException("connection reset");
            if (IsSubscriptionLookup(request)) return NotFound();
            if (IsSubscriptionCreate(request)) return Json(HttpStatusCode.OK, SubscriptionJson(77));
            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var result = await service.SubscribeAsync("eshop-pro");

        Assert.IsFalse(result.AlreadyExisted);
        Assert.AreEqual(77, result.Subscription.Id);
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/customers.json")));

        var claim = db.MaxioCustomerClaims.Find(CustomerReference);
        Assert.IsNotNull(claim);
        Assert.AreEqual(42, claim!.MaxioCustomerId);
    }

    [TestMethod]
    public async Task Subscribe_SettlesUnknownSubscriptionCreation_ByReRead()
    {
        // UNKNOWN OUTCOMES row 2: the connection fails on POST /subscriptions; the subsequent
        // GET /subscriptions/lookup.json?reference=… succeeds. The endpoint must return the
        // found subscription and the claim row must record it.
        var subscriptionLookups = 0;
        var (service, db, handler) = CreateService(request =>
        {
            if (IsPlansWalk(request)) return Json(HttpStatusCode.OK, PlansJson);
            if (IsCustomerLookup(request)) return Json(HttpStatusCode.OK, CustomerJson(7));
            if (IsSubscriptionLookup(request))
            {
                return ++subscriptionLookups == 1
                    ? NotFound()                                   // absent before the create
                    : Json(HttpStatusCode.OK, SubscriptionJson(77)); // found on the settlement re-read
            }
            if (IsSubscriptionCreate(request)) throw new HttpRequestException("connection reset");
            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var result = await service.SubscribeAsync("eshop-pro");

        Assert.IsTrue(result.AlreadyExisted); // settled as an existing subscription
        Assert.AreEqual(77, result.Subscription.Id);
        Assert.AreEqual("active", result.Subscription.State);

        var claim = db.MaxioSubscriptionClaims.Find(SubscriptionReference);
        Assert.IsNotNull(claim);
        Assert.AreEqual(77, claim!.MaxioSubscriptionId);
        Assert.AreEqual("active", claim.SubscriptionState);
    }

    [TestMethod]
    public async Task Subscribe_IsIdempotent_ExistingSubscriptionIsReturnedWithoutAnyWrite()
    {
        var (service, db, handler) = CreateService(request =>
        {
            if (IsPlansWalk(request)) return Json(HttpStatusCode.OK, PlansJson);
            if (IsCustomerLookup(request)) return Json(HttpStatusCode.OK, CustomerJson(7));
            if (IsSubscriptionLookup(request)) return Json(HttpStatusCode.OK, SubscriptionJson(77));
            throw new InvalidOperationException($"No write expected, got: {request.Method} {request.RequestUri}");
        });

        var result = await service.SubscribeAsync("eshop-pro");

        Assert.IsTrue(result.AlreadyExisted);
        Assert.AreEqual(77, result.Subscription.Id);
        Assert.AreEqual(0, handler.Requests.Count(r => r.Method != HttpMethod.Get));
        Assert.AreEqual(0, await db.MaxioSubscriptionClaims.CountAsync());
    }

    [TestMethod]
    public async Task Subscribe_SecondClaimIsRefusedByTheStore_ThrowsDuplicate()
    {
        // The claim is saved BEFORE the SDK call; the store (primary key) refuses the second
        // caller — the write never reaches the provider.
        var (service, db, handler) = CreateService(request =>
        {
            if (IsPlansWalk(request)) return Json(HttpStatusCode.OK, PlansJson);
            if (IsCustomerLookup(request)) return Json(HttpStatusCode.OK, CustomerJson(7));
            if (IsSubscriptionLookup(request)) return NotFound();
            throw new InvalidOperationException($"No write expected, got: {request.Method} {request.RequestUri}");
        });

        db.MaxioSubscriptionClaims.Add(new MaxioSubscriptionClaim
        {
            ClaimKey = SubscriptionReference,
            CreatedAtUtc = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();

        await Assert.ThrowsExceptionAsync<DuplicateException>(() => service.SubscribeAsync("eshop-pro"));

        Assert.AreEqual(0, handler.Requests.Count(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task Subscribe_UnknownPlanHandle_IsRejectedWithoutAnyWrite()
    {
        // CROSS-OPERATION INVARIANT: the plan handle must be one the configured family offers.
        var (service, db, handler) = CreateService(request =>
        {
            if (IsPlansWalk(request)) return Json(HttpStatusCode.OK, PlansJson);
            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var ex = await Assert.ThrowsExceptionAsync<MaxioProviderException>(
            () => service.SubscribeAsync("not-a-plan"));

        Assert.AreEqual(400, ex.StatusCode);
        Assert.AreEqual(0, handler.Requests.Count(r => r.Method != HttpMethod.Get));
    }

    [TestMethod]
    public async Task GetSubscriptionPlans_MapsOfferedPlans()
    {
        var (service, db, handler) = CreateService(request =>
        {
            if (IsPlansWalk(request)) return Json(HttpStatusCode.OK, PlansJson);
            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var (plans, isTruncated) = await service.GetSubscriptionPlansAsync();

        Assert.IsFalse(isTruncated);
        Assert.AreEqual(2, plans.Count);
        Assert.AreEqual("eshop-pro", plans[0].Handle);
        Assert.AreEqual(29900L, plans[0].PriceInCents);
        Assert.AreEqual("$299.00 per month", plans[0].FormattedPrice);
        Assert.AreEqual("month", plans[0].IntervalUnit);
    }

    [TestMethod]
    public async Task GetMySubscriptions_WithoutACustomerYet_ReturnsEmpty()
    {
        var (service, db, handler) = CreateService(request =>
        {
            if (IsCustomerLookup(request)) return NotFound();
            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var subscriptions = await service.GetMySubscriptionsAsync();

        Assert.AreEqual(0, subscriptions.Count);
    }

    // ───────────────────────────────────────────── Harness

    private static (MaxioSubscriptionService Service, SubscriptionContext Db, StubHandler Handler) CreateService(
        Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var handler = new StubHandler(responder);
        var client = new MaxioAdvancedBillingClient(
            new HttpClient(handler),
            new MaxioAdvancedBillingClientOptions
            {
                // The stub never authenticates, but an unset required credential throws
                // AuthSchemeException before the stub sees the request.
                BasicAuth = new BasicAuthCredentials { Username = "test-api-key", Password = "x" }
            });

        var db = new SubscriptionContext(new DbContextOptionsBuilder<SubscriptionContext>()
            .UseInMemoryDatabase("MaxioClaims-" + Guid.NewGuid())
            .Options);

        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.Name, Username) }, authenticationType: "Test"));
        var accessor = new TestHttpContextAccessor
        {
            HttpContext = new DefaultHttpContext { User = principal }
        };

        var service = new MaxioSubscriptionService(
            client,
            new MaxioSettings { ApiKey = "test-api-key", Subdomain = "test-site", ProductFamilyHandle = "test-family" },
            db,
            accessor,
            NullLogger<MaxioSubscriptionService>.Instance);

        return (service, db, handler);
    }

    private static bool IsPlansWalk(HttpRequestMessage request) =>
        request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/product_families/");

    private static bool IsCustomerLookup(HttpRequestMessage request) =>
        request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/customers/lookup.json");

    private static bool IsCustomerCreate(HttpRequestMessage request) =>
        request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/customers.json");

    private static bool IsSubscriptionLookup(HttpRequestMessage request) =>
        request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/subscriptions/lookup.json");

    private static bool IsSubscriptionCreate(HttpRequestMessage request) =>
        request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json");

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage NotFound() =>
        new(HttpStatusCode.NotFound) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };

    private sealed class TestHttpContextAccessor : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; }
    }

    /// <summary>
    /// The SDK seam: an HttpClient backed by this handler, so no real network calls happen.
    /// Every request, in order — retries append, so this is what gets counted. Bodies are
    /// buffered inside the handler because the SDK disposes request content after each attempt.
    /// </summary>
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public List<HttpRequestMessage> Requests { get; } = new();
        public List<string?> Bodies { get; } = new();
        public string? LastBody => Bodies.Count == 0 ? null : Bodies[^1];
        public HttpRequestMessage? LastRequest => Requests.Count == 0 ? null : Requests[^1];

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? null : request.Content.ReadAsStringAsync().Result);
            var response = _responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}