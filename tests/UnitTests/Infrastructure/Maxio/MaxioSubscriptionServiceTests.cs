using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionBilling;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

/// <summary>
/// Tests for MaxioSubscriptionService through the SDK's HttpClient stub seam (dotnet-testing):
/// the scripted queue asserts the exact call sequence, the captured bodies assert what the
/// service sends, and the claim store is asserted after each flow. Covers the plan's
/// DUPLICATE CLAIMS and UNKNOWN OUTCOMES rows and the per-operation error ladders.
/// </summary>
public class MaxioSubscriptionServiceTests
{
    private static int CountPostsWith(StubHandler handler, string bodyMarker)
    {
        var count = 0;
        for (var i = 0; i < handler.Requests.Count; i++)
        {
            if (handler.Requests[i].Method.Method == "POST" && handler.Bodies[i]?.Contains(bodyMarker) == true)
            {
                count++;
            }
        }

        return count;
    }

    // -----------------------------------------------------------------
    // Plan catalog (GET /api/subscription-plans data path)
    // -----------------------------------------------------------------

    [Fact]
    public async Task GetPlans_MapsProductsAndDropsArchived()
    {
        var responder = new ScriptedResponder(StubReply.Ok(MaxioFixtures.TwoPlansOneArchived));
        var handler = new StubHandler(responder.Respond);
        var (service, _) = MaxioTestHarness.Create(handler);

        var plans = await service.GetPlansAsync();

        Assert.Equal(2, plans.Count);   // the archived product is dropped
        var pro = Assert.Single(plans, p => p.Handle == "eshop-pro");
        Assert.Equal("Pro Plan", pro.Name);
        Assert.Equal(29900L, pro.PriceInCents);
        Assert.Equal(1, pro.Interval);
        Assert.Equal("month", pro.IntervalUnit);
        Assert.False(pro.RequireCreditCard);

        // One request only: the short page ends the walk; the page size is the provider maximum.
        Assert.Equal(0, responder.Remaining);
        Assert.Single(handler.Requests);
        Assert.Contains("test-family", handler.Requests[0].RequestUri!.PathAndQuery);
        Assert.Contains("per_page=200", handler.Requests[0].RequestUri!.Query);
    }

    [Fact]
    public async Task GetPlans_WalksPagesUntilAShortPage()
    {
        var responder = new ScriptedResponder(
            StubReply.Ok(MaxioFixtures.ProductsPage(200)),
            StubReply.Ok(MaxioFixtures.ProductsPage(1, "extra")));
        var handler = new StubHandler(responder.Respond);
        var (service, _) = MaxioTestHarness.Create(handler);

        var plans = await service.GetPlansAsync();

        Assert.Equal(201, plans.Count);
        Assert.Equal(0, responder.Remaining);
        Assert.Contains("page=2", handler.Requests[1].RequestUri!.Query);
        Assert.Contains("per_page=200", handler.Requests[0].RequestUri!.Query);
        Assert.Contains("test-family", handler.Requests[0].RequestUri!.PathAndQuery);
    }

    // -----------------------------------------------------------------
    // Subscribe (POST /api/subscriptions) — happy path
    // -----------------------------------------------------------------

    [Fact]
    public async Task Subscribe_EnsuresCustomerThenSubscribesAndConfirms()
    {
        var responder = new ScriptedResponder(
            StubReply.Ok(MaxioFixtures.OnePlan),          // plan listing (validation)
            StubReply.Status404(),                        // customer lookup: no customer yet
            StubReply.Created(MaxioFixtures.Customer),    // create customer
            StubReply.Ok(MaxioFixtures.Subscription));    // create subscription
        var handler = new StubHandler(responder.Respond);
        var (service, db) = MaxioTestHarness.Create(handler);

        var result = await service.SubscribeAsync(MaxioTestHarness.UserName, MaxioTestHarness.PlanHandle);

        // Confirmation fields: plan / price / state / next-billing-date.
        Assert.Equal(456, result.SubscriptionId);
        Assert.Equal("active", result.State);
        Assert.Equal("eshop-pro", result.ProductHandle);
        Assert.Equal("Pro Plan", result.ProductName);
        Assert.Equal(29900L, result.ProductPriceInCents);
        Assert.Equal(29900L, result.CurrentBillingAmountInCents);
        Assert.Equal(new DateTimeOffset(2027, 1, 21, 0, 0, 0, TimeSpan.Zero), result.NextBillingDate);
        Assert.NotNull(result.ActivatedAt);

        // Exact call sequence: plans GET, customer lookup GET, customer POST, subscription POST.
        Assert.Equal(0, responder.Remaining);
        Assert.Equal(4, handler.Requests.Count);
        Assert.Equal(new[] { "GET", "GET", "POST", "POST" }, handler.Requests.Select(r => r.Method.Method));

        // The family is addressed by handle; the plan walk uses the provider max page size.
        Assert.Contains("test-family", handler.Requests[0].RequestUri!.PathAndQuery);

        // CreateCustomer carries the deterministic reference + derived display name + the username as email.
        var customerBody = handler.Bodies[2]!;
        Assert.Contains("\"first_name\":\"Demouser\"", customerBody);
        Assert.Contains("\"last_name\":\"User\"", customerBody);
        Assert.Contains("\"email\":\"demouser@microsoft.com\"", customerBody);
        Assert.Contains("\"reference\":\"eshop-user-", customerBody);

        // CreateSubscription carries the product handle, the stored customer id, the deterministic
        // reference and a future first-billing date (no payment captured at signup).
        var subscriptionBody = handler.Bodies[3]!;
        Assert.Contains("\"product_handle\":\"eshop-pro\"", subscriptionBody);
        Assert.Contains("\"customer_id\":123", subscriptionBody);
        Assert.Contains("\"reference\":\"eshop-", subscriptionBody);
        Assert.Contains("\"next_billing_at\":", subscriptionBody);

        // Claims recorded the results (claim → SDK call → record).
        var customerClaim = await db.MaxioCustomerClaims.AsNoTracking().SingleAsync();
        Assert.Equal(123, customerClaim.CustomerId);
        var subscriptionClaim = await db.MaxioSubscriptionClaims.AsNoTracking().SingleAsync();
        Assert.Equal(456, subscriptionClaim.SubscriptionId);
        Assert.Equal("active", subscriptionClaim.State);
        Assert.Equal(123, subscriptionClaim.CustomerId);
    }

    [Fact]
    public async Task Subscribe_IdempotentDoubleClick_CreatesNothingTwice()
    {
        var responder = new ScriptedResponder();
        var handler = new StubHandler(responder.Respond);
        var dbName = MaxioTestHarness.DbName();

        // First click: full flow.
        responder.Enqueue(
            StubReply.Ok(MaxioFixtures.OnePlan),
            StubReply.Status404(),
            StubReply.Created(MaxioFixtures.Customer),
            StubReply.Ok(MaxioFixtures.Subscription));
        var (service1, db1) = MaxioTestHarness.Create(handler, dbName);
        var first = await service1.SubscribeAsync(MaxioTestHarness.UserName, MaxioTestHarness.PlanHandle);

        // Second click (a different scoped context over the same store): the customer claim is
        // already settled, the subscription claim insert is refused by the primary key, and the
        // conflict path re-reads the provider by the same reference instead of writing again.
        responder.Enqueue(
            StubReply.Ok(MaxioFixtures.OnePlan),
            StubReply.Ok(MaxioFixtures.Subscription));   // FindSubscription reconciliation re-read
        var (service2, db2) = MaxioTestHarness.Create(handler, dbName);
        var second = await service2.SubscribeAsync(MaxioTestHarness.UserName, MaxioTestHarness.PlanHandle);

        Assert.Equal(first.SubscriptionId, second.SubscriptionId);
        Assert.Equal(456, second.SubscriptionId);
        Assert.Equal("active", second.State);

        // Exactly one customer POST and one subscription POST across both clicks.
        Assert.Equal(1, CountPostsWith(handler, "first_name"));
        Assert.Equal(1, CountPostsWith(handler, "product_handle"));

        // Both claim rows are settled once.
        Assert.Equal(123, (await db2.MaxioCustomerClaims.AsNoTracking().SingleAsync()).CustomerId);
        Assert.Equal(456, (await db2.MaxioSubscriptionClaims.AsNoTracking().SingleAsync()).SubscriptionId);
    }

    // -----------------------------------------------------------------
    // Subscribe — unknown outcomes (UNKNOWN OUTCOMES rows)
    // -----------------------------------------------------------------

    [Fact]
    public async Task Subscribe_CustomerCreateConnectionFailure_SettlesByReRead()
    {
        // UNKNOWN OUTCOMES row for CreateCustomer: the connection fails after the provider
        // may have created the customer — the catch re-reads by the same reference.
        var responder = new ScriptedResponder(
            StubReply.Ok(MaxioFixtures.OnePlan),
            StubReply.Status404(),                        // pre-create lookup: absent
            StubReply.ConnectionFailure(),                // the customer create may have landed…
            StubReply.Ok(MaxioFixtures.Customer),         // …the re-read by reference settles it
            StubReply.Ok(MaxioFixtures.Subscription));
        var handler = new StubHandler(responder.Respond);
        var (service, db) = MaxioTestHarness.Create(handler);

        var result = await service.SubscribeAsync(MaxioTestHarness.UserName, MaxioTestHarness.PlanHandle);

        Assert.Equal(456, result.SubscriptionId);
        Assert.Equal(0, responder.Remaining);

        // The customer create was sent exactly once (POSTs are never resent), and the claim
        // recorded the recovered customer id.
        Assert.Equal(1, CountPostsWith(handler, "first_name"));
        Assert.Equal(123, (await db.MaxioCustomerClaims.AsNoTracking().SingleAsync()).CustomerId);
    }

    [Fact]
    public async Task Subscribe_ConnectionFailureAfterPossibleCreate_SettlesByReRead()
    {
        var responder = new ScriptedResponder(
            StubReply.Ok(MaxioFixtures.OnePlan),
            StubReply.Status404(),
            StubReply.Created(MaxioFixtures.Customer),
            StubReply.ConnectionFailure(),               // the write may have landed…
            StubReply.Ok(MaxioFixtures.Subscription));   // …the re-read by reference settles it
        var handler = new StubHandler(responder.Respond);
        var (service, db) = MaxioTestHarness.Create(handler);

        var result = await service.SubscribeAsync(MaxioTestHarness.UserName, MaxioTestHarness.PlanHandle);

        Assert.Equal(456, result.SubscriptionId);
        Assert.Equal("active", result.State);

        // The write was sent exactly once — POSTs are never resent (MaxRetries = 0).
        Assert.Equal(1, CountPostsWith(handler, "product_handle"));
        Assert.Equal(0, responder.Remaining);

        // The claim records the settled outcome.
        var claim = await db.MaxioSubscriptionClaims.AsNoTracking().SingleAsync();
        Assert.Equal(456, claim.SubscriptionId);
    }

    [Fact]
    public async Task Subscribe_ConnectionFailureAndReReadAlsoFails_RetainsClaimAndReportsUnknown()
    {
        var responder = new ScriptedResponder(
            StubReply.Ok(MaxioFixtures.OnePlan),
            StubReply.Status404(),
            StubReply.Created(MaxioFixtures.Customer),
            StubReply.ConnectionFailure(),               // the write may have landed…
            // …and the reconciliation lookup fails too. The SDK retries GETs on transport
            // failures (GET is idempotent — default MaxRetries 3), so every attempt is scripted.
            StubReply.ConnectionFailure(),
            StubReply.ConnectionFailure(),
            StubReply.ConnectionFailure(),
            StubReply.ConnectionFailure());
        var handler = new StubHandler(responder.Respond);
        var (service, db) = MaxioTestHarness.Create(handler);

        var ex = await Assert.ThrowsAsync<MaxioSubscriptionException>(
            () => service.SubscribeAsync(MaxioTestHarness.UserName, MaxioTestHarness.PlanHandle));

        Assert.Equal(503, ex.StatusCode);
        Assert.Equal(1, CountPostsWith(handler, "product_handle"));

        // The claim is retained (outcome unknown, not failed) so a later attempt reconciles it.
        var claim = await db.MaxioSubscriptionClaims.AsNoTracking().SingleAsync();
        Assert.Null(claim.SubscriptionId);
    }

    [Fact]
    public async Task Subscribe_ConnectionFailureAndReReadNotFound_ReleasesClaimAndReportsFailure()
    {
        var responder = new ScriptedResponder(
            StubReply.Ok(MaxioFixtures.OnePlan),
            StubReply.Status404(),
            StubReply.Created(MaxioFixtures.Customer),
            StubReply.ConnectionFailure(),
            StubReply.Status404());                      // authoritative: the reference matches nothing
        var handler = new StubHandler(responder.Respond);
        var (service, db) = MaxioTestHarness.Create(handler);

        var ex = await Assert.ThrowsAsync<MaxioSubscriptionException>(
            () => service.SubscribeAsync(MaxioTestHarness.UserName, MaxioTestHarness.PlanHandle));

        Assert.Null(ex.StatusCode);

        // The write did not land: the claim is released so a corrected retry can proceed;
        // the customer claim (settled earlier) remains.
        Assert.Empty(await db.MaxioSubscriptionClaims.AsNoTracking().ToListAsync());
        Assert.Equal(123, (await db.MaxioCustomerClaims.AsNoTracking().SingleAsync()).CustomerId);
    }

    // -----------------------------------------------------------------
    // Subscribe — validation and provider refusals
    // -----------------------------------------------------------------

    [Fact]
    public async Task Subscribe_PlanNotInConfiguredFamily_ThrowsBeforeAnyWrite()
    {
        var responder = new ScriptedResponder(StubReply.Ok(MaxioFixtures.TwoPlansOneArchived));
        var handler = new StubHandler(responder.Respond);
        var (service, _) = MaxioTestHarness.Create(handler);

        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(
            () => service.SubscribeAsync(MaxioTestHarness.UserName, "not-a-plan"));

        Assert.DoesNotContain(handler.Requests, r => r.Method.Method == "POST");
        Assert.Single(handler.Requests);   // the family listing only
    }

    [Fact]
    public async Task Subscribe_ProviderRefuses_ReleasesClaimAndSurfacesProviderStatusAndDetail()
    {
        var responder = new ScriptedResponder(
            StubReply.Ok(MaxioFixtures.OnePlan),
            StubReply.Status404(),
            StubReply.Created(MaxioFixtures.Customer),
            StubReply.Unprocessable("""{"errors":["Credit card is required for this plan"]}"""));
        var handler = new StubHandler(responder.Respond);
        var (service, db) = MaxioTestHarness.Create(handler);

        var ex = await Assert.ThrowsAsync<MaxioSubscriptionException>(
            () => service.SubscribeAsync(MaxioTestHarness.UserName, MaxioTestHarness.PlanHandle));

        Assert.Equal(422, ex.StatusCode);
        Assert.Contains("Credit card is required for this plan", ex.Message);

        // Provider refused the call → the claim is released so a corrected retry can proceed.
        Assert.Empty(await db.MaxioSubscriptionClaims.AsNoTracking().ToListAsync());
        Assert.Equal(123, (await db.MaxioCustomerClaims.AsNoTracking().SingleAsync()).CustomerId);
    }

    [Fact]
    public async Task EnsureCustomer_DuplicateReferenceRefusal_RecoversByIdLookup()
    {
        // A race with another process: CreateCustomer is refused as a duplicate reference;
        // the service re-reads by the same reference and settles instead of failing.
        var responder = new ScriptedResponder(
            StubReply.Ok(MaxioFixtures.OnePlan),
            StubReply.Status404(),                        // pre-create lookup: absent
            StubReply.Unprocessable("""{"errors":{"customer":"Reference has already been taken"}}"""),
            StubReply.Ok(MaxioFixtures.Customer),         // recovery re-read finds the customer
            StubReply.Ok(MaxioFixtures.Subscription));
        var handler = new StubHandler(responder.Respond);
        var (service, db) = MaxioTestHarness.Create(handler);

        var result = await service.SubscribeAsync(MaxioTestHarness.UserName, MaxioTestHarness.PlanHandle);

        Assert.Equal(456, result.SubscriptionId);
        Assert.Equal(0, responder.Remaining);
        Assert.Equal(123, (await db.MaxioCustomerClaims.AsNoTracking().SingleAsync()).CustomerId);
    }

    // -----------------------------------------------------------------
    // My subscriptions (GET /api/my-subscriptions data path)
    // -----------------------------------------------------------------

    [Fact]
    public async Task GetMySubscriptions_NoCustomerYet_ReturnsEmptyList()
    {
        var responder = new ScriptedResponder(StubReply.Status404());
        var handler = new StubHandler(responder.Respond);
        var (service, _) = MaxioTestHarness.Create(handler);

        var subscriptions = await service.GetMySubscriptionsAsync(MaxioTestHarness.UserName);

        Assert.Empty(subscriptions);
        Assert.Single(handler.Requests);
        Assert.Equal("GET", handler.Requests[0].Method.Method);
    }

    [Fact]
    public async Task GetMySubscriptions_ReturnsProviderState()
    {
        var responder = new ScriptedResponder(
            StubReply.Ok(MaxioFixtures.Customer),
            StubReply.Ok(MaxioFixtures.TwoSubscriptions()));
        var handler = new StubHandler(responder.Respond);
        var (service, _) = MaxioTestHarness.Create(handler);

        var subscriptions = await service.GetMySubscriptionsAsync(MaxioTestHarness.UserName);

        Assert.Equal(2, subscriptions.Count);

        var active = Assert.Single(subscriptions, s => s.SubscriptionId == 456);
        Assert.Equal("active", active.State);
        Assert.Equal("eshop-pro", active.ProductHandle);
        Assert.Equal(new DateTimeOffset(2027, 1, 21, 0, 0, 0, TimeSpan.Zero), active.NextBillingDate);

        var canceled = Assert.Single(subscriptions, s => s.SubscriptionId == 789);
        Assert.Equal("canceled", canceled.State);
        Assert.Equal("Basic Plan", canceled.ProductName);

        // The listing reads the customer's subscriptions by the stored customer id.
        Assert.Contains("123", handler.Requests[1].RequestUri!.PathAndQuery);
    }
}