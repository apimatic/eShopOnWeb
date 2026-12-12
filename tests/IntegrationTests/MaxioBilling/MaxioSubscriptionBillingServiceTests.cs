using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Tests.Shared;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.MaxioBilling;

public class MaxioSubscriptionBillingServiceTests
{
    private const string CustomerReference = "eshop:demouser@microsoft.com";

    // ------------------------------------------------------------------ plans

    [Fact]
    public async Task GetPlans_ReturnsOnlySubscribablePlans_CheapestFirst()
    {
        using var harness = new BillingHarness();
        var (scope, billing) = harness.NewRequest();
        using var _ = scope;

        var catalog = await billing.GetPlansAsync();

        Assert.Equal(FakeMaxio.FamilyHandle, catalog.ProductFamilyHandle);
        Assert.False(catalog.Truncated);
        Assert.Equal(new[] { "fake-basic", "fake-pro" }, catalog.Plans.Select(p => p.Handle));
        Assert.Equal(29900, catalog.Plans[1].PriceInCents);
        Assert.Equal("month", catalog.Plans[1].IntervalUnit);
    }

    [Fact]
    public async Task GetPlans_SetsTruncated_WhenThePageCapStopsTheWalk()
    {
        var maxio = new FakeMaxio();
        maxio.Products.Clear();
        for (var i = 0; i < 1200; i++)
        {
            maxio.Products.Add(FakeMaxio.Product(10_000 + i, $"bulk-{i:D4}", $"Bulk {i}", 100 + i));
        }

        using var harness = new BillingHarness(maxio);
        var (scope, billing) = harness.NewRequest();
        using var _ = scope;

        var catalog = await billing.GetPlansAsync();

        Assert.True(catalog.Truncated);
        Assert.Equal(1000, catalog.Plans.Count);
        Assert.Equal(5, maxio.Count("GET", "/product_families/"));
    }

    [Fact]
    public async Task GetPlans_UnknownFamily_IsAProviderFailureNotAnEmptyCatalog()
    {
        using var harness = new BillingHarness(settings: new Dictionary<string, string?> { ["Maxio:ProductFamilyHandle"] = "no-such-family" });
        var (scope, billing) = harness.NewRequest();
        using var _ = scope;

        var ex = await Assert.ThrowsAsync<BillingUnavailableException>(() => billing.GetPlansAsync());
        Assert.Equal(404, ex.ProviderStatusCode);
    }

    // ------------------------------------------------------------------ subscribe: happy paths

    [Fact]
    public async Task Subscribe_CreatesCustomerAndSubscription_AndReportsPlanPriceStateAndNextBilling()
    {
        using var harness = new BillingHarness();
        var (scope, billing) = harness.NewRequest();
        using var _ = scope;

        var result = await billing.SubscribeAsync(BillingHarness.Shopper, "fake-pro");

        Assert.Equal(SubscribeOutcome.Created, result.Outcome);
        Assert.NotNull(result.Subscription);
        Assert.Equal("active", result.Subscription!.State);
        Assert.Equal("fake-pro", result.Subscription.ProductHandle);
        Assert.Equal(29900, result.Subscription.PriceInCents);
        Assert.NotNull(result.Subscription.NextBillingAt);
        Assert.Equal(1, harness.Maxio.Count("POST", "/customers.json"));
        Assert.Equal(1, harness.Maxio.Count("POST", "/subscriptions.json"));

        // The subscription carries the enrollment reference recorded locally, so it can always be found again.
        var enrollment = await harness.NewDb().SubscriptionEnrollments.SingleAsync();
        Assert.Equal(SubscriptionEnrollmentStatus.Active, enrollment.Status);
        Assert.Equal(enrollment.EnrollmentReference, (string?)harness.Maxio.Subscriptions.Single()["reference"]);
        var link = await harness.NewDb().BillingCustomerLinks.SingleAsync();
        Assert.Equal(CustomerReference, link.CustomerReference);
        Assert.Equal(BillingCustomerLinkStatus.Linked, link.Status);
    }

    [Fact]
    public async Task Subscribe_Twice_ReturnsTheExistingSubscription_WithoutASecondCreate()
    {
        using var harness = new BillingHarness();
        var (s1, first) = harness.NewRequest();
        var (s2, second) = harness.NewRequest();
        using var _1 = s1;
        using var _2 = s2;

        var created = await first.SubscribeAsync(BillingHarness.Shopper, "fake-pro");
        var repeated = await second.SubscribeAsync(BillingHarness.Shopper, "fake-pro");

        Assert.Equal(SubscribeOutcome.Created, created.Outcome);
        Assert.Equal(SubscribeOutcome.AlreadySubscribed, repeated.Outcome);
        Assert.Equal(created.Subscription!.SubscriptionId, repeated.Subscription!.SubscriptionId);
        Assert.Equal(1, harness.Maxio.Count("POST", "/customers.json"));
        Assert.Equal(1, harness.Maxio.Count("POST", "/subscriptions.json"));
    }

    [Fact]
    public async Task Subscribe_ConcurrentDoubleClick_OnlyOneCreateReachesMaxio()
    {
        var maxio = new FakeMaxio { HoldSubscriptionCreate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var harness = new BillingHarness(maxio);
        var (s1, first) = harness.NewRequest();
        var (s2, second) = harness.NewRequest();
        using var _1 = s1;
        using var _2 = s2;

        var inFlight = first.SubscribeAsync(BillingHarness.Shopper, "fake-pro");
        await maxio.SubscriptionCreateArrived.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // The second click is refused by the store's primary key before it can reach Maxio.
        await Assert.ThrowsAsync<SubscriptionInProgressException>(() => second.SubscribeAsync(BillingHarness.Shopper, "fake-pro"));

        maxio.HoldSubscriptionCreate.SetResult();
        var result = await inFlight;

        Assert.Equal(SubscribeOutcome.Created, result.Outcome);
        Assert.Equal(1, maxio.Count("POST", "/subscriptions.json"));
        Assert.Equal(1, maxio.Count("POST", "/customers.json"));
    }

    [Fact]
    public async Task Subscribe_ReusesTheMaxioCustomerThatAlreadyHasTheShoppersReference()
    {
        var maxio = new FakeMaxio();
        maxio.SeedCustomer(CustomerReference, 4242);
        using var harness = new BillingHarness(maxio);
        var (scope, billing) = harness.NewRequest();
        using var _ = scope;

        var result = await billing.SubscribeAsync(BillingHarness.Shopper, "fake-basic");

        Assert.Equal(SubscribeOutcome.Created, result.Outcome);
        Assert.Equal(0, maxio.Count("POST", "/customers.json"));
        Assert.Equal(4242, (int)maxio.Subscriptions.Single()["customer"]!["id"]!);
    }

    [Fact]
    public async Task Subscribe_AfterLocalStateIsLost_AdoptsTheLiveSubscriptionInsteadOfCreatingAnother()
    {
        var maxio = new FakeMaxio();
        using (var beforeRestart = new BillingHarness(maxio))
        {
            var (scope, billing) = beforeRestart.NewRequest();
            using var _ = scope;
            await billing.SubscribeAsync(BillingHarness.Shopper, "fake-pro");
        }

        // A restart with the in-memory store: same Maxio site, empty local tables.
        using var afterRestart = new BillingHarness(maxio);
        var (scope2, billing2) = afterRestart.NewRequest();
        using var _2 = scope2;

        var result = await billing2.SubscribeAsync(BillingHarness.Shopper, "fake-pro");

        Assert.Equal(SubscribeOutcome.AlreadySubscribed, result.Outcome);
        Assert.Equal(1, maxio.Count("POST", "/subscriptions.json"));
        Assert.Equal(1, maxio.Count("POST", "/customers.json"));
    }

    [Fact]
    public async Task Subscribe_AfterTheRecordedSubscriptionWasCanceled_CreatesANewOne()
    {
        using var harness = new BillingHarness();
        var (s1, first) = harness.NewRequest();
        using var _1 = s1;
        await first.SubscribeAsync(BillingHarness.Shopper, "fake-pro");
        harness.Maxio.CancelAll("fake-pro");

        var (s2, second) = harness.NewRequest();
        using var _2 = s2;
        var result = await second.SubscribeAsync(BillingHarness.Shopper, "fake-pro");

        Assert.Equal(SubscribeOutcome.Created, result.Outcome);
        Assert.Equal(2, harness.Maxio.Count("POST", "/subscriptions.json"));
    }

    // ------------------------------------------------------------------ subscribe: unknown outcomes

    [Fact]
    public async Task Subscribe_ConnectionDropsAfterMaxioCreatedTheSubscription_SettlesByReference()
    {
        var maxio = new FakeMaxio { DropConnectionAfterCreatingSubscriptions = 1 };
        using var harness = new BillingHarness(maxio);
        var (scope, billing) = harness.NewRequest();
        using var _ = scope;

        var result = await billing.SubscribeAsync(BillingHarness.Shopper, "fake-pro");

        Assert.Equal(SubscribeOutcome.Created, result.Outcome);
        Assert.Equal(maxio.Subscriptions.Single()["id"]!.GetValue<int>(), result.Subscription!.SubscriptionId);
        Assert.Equal(1, maxio.Count("POST", "/subscriptions.json")); // never re-sent
        Assert.Equal(1, maxio.Count("GET", "/subscriptions/lookup.json"));
    }

    [Fact]
    public async Task Subscribe_UnconfirmedOutcome_StaysPending_NeverDuplicates_AndIsRetriedOnlyOnceProvenAbsent()
    {
        var maxio = new FakeMaxio { DropConnectionBeforeCreatingSubscriptions = 1 };
        using var harness = new BillingHarness(maxio);

        var (s1, first) = harness.NewRequest();
        using var _1 = s1;
        var pending = await first.SubscribeAsync(BillingHarness.Shopper, "fake-pro");
        Assert.Equal(SubscribeOutcome.PendingConfirmation, pending.Outcome);
        Assert.Equal(SubscriptionEnrollmentStatus.Unknown, (await harness.NewDb().SubscriptionEnrollments.SingleAsync()).Status);

        // An immediate retry re-reads Maxio but does not create: the first send could still surface.
        var (s2, second) = harness.NewRequest();
        using var _2 = s2;
        var retried = await second.SubscribeAsync(BillingHarness.Shopper, "fake-pro");
        Assert.Equal(SubscribeOutcome.PendingConfirmation, retried.Outcome);
        Assert.Equal(1, maxio.Count("POST", "/subscriptions.json"));

        // Once Maxio has provably nothing for the old reference and the claim is stale, a new attempt is allowed.
        harness.Clock.Advance(TimeSpan.FromMinutes(4));
        var (s3, third) = harness.NewRequest();
        using var _3 = s3;
        var created = await third.SubscribeAsync(BillingHarness.Shopper, "fake-pro");

        Assert.Equal(SubscribeOutcome.Created, created.Outcome);
        Assert.Equal(2, maxio.Count("POST", "/subscriptions.json"));
        Assert.Single(maxio.Subscriptions);
    }

    [Fact]
    public async Task Subscribe_UnknownOutcome_IsSettledByMySubscriptions()
    {
        var maxio = new FakeMaxio { DropConnectionAfterCreatingSubscriptions = 1, HideSubscriptionsFromLookup = true };
        using var harness = new BillingHarness(maxio);
        // Make the list fallback miss too, so the subscribe itself cannot confirm.
        maxio.Override = r => r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json") && maxio.Subscriptions.Count > 0 && !_listAllowed
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", Encoding.UTF8, "application/json") }
            : null;

        var (s1, first) = harness.NewRequest();
        using var _1 = s1;
        var pending = await first.SubscribeAsync(BillingHarness.Shopper, "fake-pro");
        Assert.Equal(SubscribeOutcome.PendingConfirmation, pending.Outcome);

        // Maxio becomes readable again: my-subscriptions settles the enrollment by its reference.
        maxio.HideSubscriptionsFromLookup = false;
        _listAllowed = true;
        var (s2, second) = harness.NewRequest();
        using var _2 = s2;
        var mine = await second.GetSubscriptionsAsync(BillingHarness.Shopper);

        Assert.Empty(mine.PendingConfirmationProductHandles);
        Assert.Single(mine.Subscriptions);
        Assert.Equal(SubscriptionEnrollmentStatus.Active, (await harness.NewDb().SubscriptionEnrollments.SingleAsync()).Status);
        Assert.Equal(1, maxio.Count("POST", "/subscriptions.json"));
    }

    private bool _listAllowed;

    [Fact]
    public async Task Subscribe_ConnectionDropsAfterMaxioCreatedTheCustomer_SettlesByReference()
    {
        var maxio = new FakeMaxio { DropConnectionAfterCreatingCustomers = 1 };
        using var harness = new BillingHarness(maxio);
        var (scope, billing) = harness.NewRequest();
        using var _ = scope;

        var result = await billing.SubscribeAsync(BillingHarness.Shopper, "fake-basic");

        Assert.Equal(SubscribeOutcome.Created, result.Outcome);
        Assert.Equal(1, maxio.Count("POST", "/customers.json")); // never re-sent
        Assert.Equal(2, maxio.Count("GET", "/customers/lookup.json")); // initial lookup + settlement
    }

    // ------------------------------------------------------------------ subscribe: refusals

    [Theory]
    [InlineData("no-such-plan")]
    [InlineData("fake-archived")]
    [InlineData("fake-card")]
    public async Task Subscribe_PlanNotInTheCatalog_IsRefusedBeforeAnyWrite(string handle)
    {
        using var harness = new BillingHarness();
        var (scope, billing) = harness.NewRequest();
        using var _ = scope;

        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => billing.SubscribeAsync(BillingHarness.Shopper, handle));

        Assert.Equal(0, harness.Maxio.Count("POST", "/"));
        Assert.Empty(await harness.NewDb().SubscriptionEnrollments.ToListAsync());
    }

    [Fact]
    public async Task Subscribe_RejectedByMaxio_SurfacesTheErrors_AndReleasesTheClaim()
    {
        using var harness = new BillingHarness();
        harness.Maxio.Override = r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/subscriptions.json"
            ? new HttpResponseMessage((HttpStatusCode)422)
            {
                Content = new StringContent("{\"errors\":[\"A payment profile is required.\"]}", Encoding.UTF8, "application/json"),
            }
            : null;
        var (s1, first) = harness.NewRequest();
        using var _1 = s1;

        var ex = await Assert.ThrowsAsync<BillingRequestRejectedException>(() => first.SubscribeAsync(BillingHarness.Shopper, "fake-pro"));
        Assert.Equal(422, ex.StatusCode);
        Assert.Contains("A payment profile is required.", ex.Errors);
        Assert.Empty(await harness.NewDb().SubscriptionEnrollments.ToListAsync());

        harness.Maxio.Override = null;
        var (s2, second) = harness.NewRequest();
        using var _2 = s2;
        var result = await second.SubscribeAsync(BillingHarness.Shopper, "fake-pro");
        Assert.Equal(SubscribeOutcome.Created, result.Outcome);
    }

    [Fact]
    public async Task Subscribe_CustomerLookupFails_NeverCreatesACustomer()
    {
        using var harness = new BillingHarness();
        harness.Maxio.Override = r => r.RequestUri!.AbsolutePath == "/customers/lookup.json"
            ? new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("upstream down") }
            : null;
        var (scope, billing) = harness.NewRequest();
        using var _ = scope;

        var ex = await Assert.ThrowsAsync<BillingUnavailableException>(() => billing.SubscribeAsync(BillingHarness.Shopper, "fake-pro"));

        Assert.Equal(502, ex.ProviderStatusCode);
        Assert.Equal(0, harness.Maxio.Count("POST", "/"));
        Assert.Empty(await harness.NewDb().SubscriptionEnrollments.ToListAsync());
        Assert.Empty(await harness.NewDb().BillingCustomerLinks.ToListAsync());
    }

    [Fact]
    public async Task Subscribe_MaxioRefusesOurCredentials_IsUnavailableNotTheShoppersFault()
    {
        using var harness = new BillingHarness();
        harness.Maxio.Override = r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/subscriptions.json"
            ? new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("") }
            : null;
        var (scope, billing) = harness.NewRequest();
        using var _ = scope;

        var ex = await Assert.ThrowsAsync<BillingUnavailableException>(() => billing.SubscribeAsync(BillingHarness.Shopper, "fake-pro"));

        Assert.Equal(401, ex.ProviderStatusCode);
        Assert.Empty(await harness.NewDb().SubscriptionEnrollments.ToListAsync());
    }

    // ------------------------------------------------------------------ my subscriptions

    [Fact]
    public async Task GetSubscriptions_WithoutAMaxioCustomer_IsEmpty_AndCreatesNothing()
    {
        using var harness = new BillingHarness();
        var (scope, billing) = harness.NewRequest();
        using var _ = scope;

        var mine = await billing.GetSubscriptionsAsync(BillingHarness.Shopper);

        Assert.Empty(mine.Subscriptions);
        Assert.Equal(0, harness.Maxio.Count("POST", "/"));
    }

    [Fact]
    public async Task GetSubscriptions_ListsWhatMaxioHolds()
    {
        using var harness = new BillingHarness();
        var (s1, first) = harness.NewRequest();
        using var _1 = s1;
        await first.SubscribeAsync(BillingHarness.Shopper, "fake-basic");
        await first.SubscribeAsync(BillingHarness.Shopper, "fake-pro");

        var (s2, second) = harness.NewRequest();
        using var _2 = s2;
        var mine = await second.GetSubscriptionsAsync(BillingHarness.Shopper);

        Assert.Equal(new[] { "fake-basic", "fake-pro" }, mine.Subscriptions.Select(s => s.ProductHandle).OrderBy(h => h));
        Assert.All(mine.Subscriptions, s => Assert.NotNull(s.NextBillingAt));
    }
}
