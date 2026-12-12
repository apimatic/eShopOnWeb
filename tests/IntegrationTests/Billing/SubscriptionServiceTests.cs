#nullable enable
using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Tests.Billing;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

/// <summary>
/// The subscribe flow end to end: real service, real Maxio SDK client, real EF claim store (in-memory),
/// fake Maxio on the HTTP seam.
/// </summary>
public class SubscriptionServiceTests
{
    private const string User = "shopper@example.com";

    [Fact]
    public async Task SubscribesThenTreatsARepeatAsAlreadySubscribed()
    {
        var h = new BillingTestHarness();

        var first = await h.NewService().SubscribeAsync(User, "eshop-pro", CancellationToken.None);
        var second = await h.NewService().SubscribeAsync(User, "eshop-pro", CancellationToken.None);

        Assert.Equal(SubscribeOutcome.Created, first.Outcome);
        Assert.Equal("active", first.Subscription!.State);
        Assert.Equal(29900, first.Subscription.PriceInCents);
        Assert.NotNull(first.Subscription.NextBillingAt);
        Assert.Equal(SubscribeOutcome.AlreadySubscribed, second.Outcome);
        Assert.Equal(first.Subscription.Id, second.Subscription!.Id);
        Assert.Equal(1, h.Maxio.Count(HttpMethod.Post, "/customers.json"));
        Assert.Equal(1, h.Maxio.Count(HttpMethod.Post, "/subscriptions.json"));
        Assert.Equal("eshop:" + User, h.Maxio.CustomersByReference.Keys.Single());
    }

    [Fact]
    public async Task ConcurrentDoubleClickCreatesExactlyOneCustomerAndOneSubscription()
    {
        var h = new BillingTestHarness();
        h.Maxio.SubscriptionPostDelay = TimeSpan.FromMilliseconds(300);

        var attempts = Enumerable.Range(0, 5).Select(_ => Task.Run(async () =>
        {
            try
            {
                return (object)await h.NewService().SubscribeAsync(User, "eshop-pro", CancellationToken.None);
            }
            catch (DuplicateException ex)
            {
                return ex;
            }
        })).ToArray();
        var results = await Task.WhenAll(attempts);

        Assert.Equal(1, h.Maxio.Count(HttpMethod.Post, "/customers.json"));
        Assert.Equal(1, h.Maxio.Count(HttpMethod.Post, "/subscriptions.json"));
        Assert.Single(results.OfType<SubscribeResult>().Where(r => r.Outcome == SubscribeOutcome.Created));
        Assert.All(results, r => Assert.True(r is SubscribeResult or DuplicateException));
    }

    [Fact]
    public async Task DifferentPlanInTheSameFamilyIsAConflict()
    {
        var h = new BillingTestHarness();
        await h.NewService().SubscribeAsync(User, "eshop-pro", CancellationToken.None);

        await Assert.ThrowsAsync<SubscriptionConflictException>(() => h.NewService().SubscribeAsync(User, "basic-plan", CancellationToken.None));
        Assert.Equal(1, h.Maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [Theory]
    [InlineData("no-such-plan")]
    [InlineData("")]
    public async Task PlanOutsideTheOfferedCatalogIsRefusedBeforeAnyWrite(string planHandle)
    {
        var h = new BillingTestHarness();

        await Assert.ThrowsAsync<PlanNotOfferedException>(() => h.NewService().SubscribeAsync(User, planHandle, CancellationToken.None));

        Assert.Equal(0, h.Maxio.Requests.Count(r => r.Method == HttpMethod.Post));
    }

    [Fact]
    public async Task PlanThatRequiresACardIsRefusedBeforeAnyWrite()
    {
        var h = new BillingTestHarness();
        h.Maxio.Products.Add(("card-plan", "Card Plan", 1000, true));

        await Assert.ThrowsAsync<PlanNotOfferedException>(() => h.NewService().SubscribeAsync(User, "card-plan", CancellationToken.None));
        Assert.Equal(0, h.Maxio.Requests.Count(r => r.Method == HttpMethod.Post));
    }

    [Fact]
    public async Task RejectedSubscriptionReleasesTheClaimSoTheShopperCanRetry()
    {
        var h = new BillingTestHarness();
        h.Maxio.SubscriptionPostFaults.Enqueue(WriteFault.Reject);

        await Assert.ThrowsAsync<BillingRequestRejectedException>(() => h.NewService().SubscribeAsync(User, "eshop-pro", CancellationToken.None));
        using (var db = h.NewContext())
        {
            Assert.Empty(db.SubscriptionEnrollments);
            Assert.Equal(BillingClaimStatus.Completed, db.BillingCustomerLinks.Single().Status); // the customer was created and linked
        }

        var retry = await h.NewService().SubscribeAsync(User, "eshop-pro", CancellationToken.None);
        Assert.Equal(SubscribeOutcome.Created, retry.Outcome);
        Assert.Equal(1, h.Maxio.Count(HttpMethod.Post, "/customers.json"));
    }

    [Fact]
    public async Task UnknownOutcomeIsRecordedThenSettledByTheNextRequestWithoutASecondWrite()
    {
        var h = new BillingTestHarness();
        h.Maxio.SubscriptionPostFaults.Enqueue(WriteFault.DropConnectionAfterWriteThenFailLookups);
        var service = h.NewService();

        var pending = await service.SubscribeAsync(User, "eshop-pro", CancellationToken.None);

        Assert.Equal(SubscribeOutcome.PendingConfirmation, pending.Outcome);
        using (var db = h.NewContext())
        {
            Assert.Equal(BillingClaimStatus.OutcomeUnknown, (await db.SubscriptionEnrollments.SingleAsync()).Status);
        }

        h.Maxio.FailLookups = false;
        var settled = await h.NewService().SubscribeAsync(User, "eshop-pro", CancellationToken.None);

        Assert.Equal(SubscribeOutcome.AlreadySubscribed, settled.Outcome);
        Assert.Equal(1, h.Maxio.Count(HttpMethod.Post, "/subscriptions.json"));
        using (var db = h.NewContext())
        {
            Assert.Equal(BillingClaimStatus.Completed, (await db.SubscriptionEnrollments.SingleAsync()).Status);
        }
    }

    [Fact]
    public async Task MySubscriptionsSettlesAnUnknownEnrollmentWhenMaxioListsIt()
    {
        var h = new BillingTestHarness();
        await h.NewService().SubscribeAsync(User, "eshop-pro", CancellationToken.None);
        using (var db = h.NewContext())
        {
            var enrollment = await db.SubscriptionEnrollments.SingleAsync();
            enrollment.MarkOutcomeUnknown(h.Clock.GetUtcNow());
            await db.SaveChangesAsync();
        }

        var subscriptions = await h.NewService().GetSubscriptionsAsync(User, CancellationToken.None);

        Assert.Single(subscriptions);
        using (var db = h.NewContext())
        {
            Assert.Equal(BillingClaimStatus.Completed, (await db.SubscriptionEnrollments.SingleAsync()).Status);
        }
    }

    [Fact]
    public async Task AfterLosingLocalStateTheExistingSubscriptionIsFoundByReferenceNotRecreated()
    {
        var h = new BillingTestHarness();
        var first = await h.NewService().SubscribeAsync(User, "eshop-pro", CancellationToken.None);

        // Simulate an app restart on the in-memory store: every claim and link is gone.
        using (var db = h.NewContext())
        {
            db.RemoveRange(db.SubscriptionEnrollments);
            db.RemoveRange(db.BillingCustomerLinks);
            await db.SaveChangesAsync();
        }

        var again = await h.NewService().SubscribeAsync(User, "eshop-pro", CancellationToken.None);

        Assert.Equal(SubscribeOutcome.AlreadySubscribed, again.Outcome);
        Assert.Equal(first.Subscription!.Id, again.Subscription!.Id);
        Assert.Equal(1, h.Maxio.Count(HttpMethod.Post, "/customers.json"));
        Assert.Equal(1, h.Maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [Fact]
    public async Task AbandonedClaimIsTakenOverAfterItsLeaseExpires()
    {
        var h = new BillingTestHarness();
        using (var db = h.NewContext())
        {
            // A request crashed after claiming the customer: Pending, lease still running.
            db.Add(new BillingCustomerLink("eshop:" + User, h.Clock.GetUtcNow(), h.Settings.ClaimLease));
            await db.SaveChangesAsync();
        }

        await Assert.ThrowsAsync<DuplicateException>(() => h.NewService().SubscribeAsync(User, "eshop-pro", CancellationToken.None));

        h.Clock.Advance(h.Settings.ClaimLease + TimeSpan.FromSeconds(1));
        var result = await h.NewService().SubscribeAsync(User, "eshop-pro", CancellationToken.None);

        Assert.Equal(SubscribeOutcome.Created, result.Outcome);
        Assert.Equal(1, h.Maxio.Count(HttpMethod.Post, "/customers.json"));
    }

    [Fact]
    public async Task MySubscriptionsNeverCreatesACustomer()
    {
        var h = new BillingTestHarness();

        var subscriptions = await h.NewService().GetSubscriptionsAsync(User, CancellationToken.None);

        Assert.Empty(subscriptions);
        Assert.Equal(0, h.Maxio.Requests.Count(r => r.Method == HttpMethod.Post));
    }

    [Fact]
    public async Task ClaimStoreRefusesASecondClaimForTheSameKeyAcrossContexts()
    {
        var h = new BillingTestHarness();
        var now = h.Clock.GetUtcNow();
        var storeA = new EfSubscriptionClaimStore(h.NewContext());
        var storeB = new EfSubscriptionClaimStore(h.NewContext());

        Assert.True(await storeA.TryAddAsync(new BillingCustomerLink("eshop:x", now, TimeSpan.FromMinutes(2)), CancellationToken.None));
        Assert.False(await storeB.TryAddAsync(new BillingCustomerLink("eshop:x", now, TimeSpan.FromMinutes(2)), CancellationToken.None));
    }

    [Fact]
    public async Task ClaimStoreLetsOnlyOneRequestTakeOverAnExpiredClaim()
    {
        var h = new BillingTestHarness();
        var now = h.Clock.GetUtcNow();
        using (var db = h.NewContext())
        {
            var stale = new BillingCustomerLink("eshop:x", now, TimeSpan.FromMinutes(2));
            stale.MarkOutcomeUnknown(now);
            db.Add(stale);
            await db.SaveChangesAsync();
        }

        var storeA = new EfSubscriptionClaimStore(h.NewContext());
        var storeB = new EfSubscriptionClaimStore(h.NewContext());
        var a = (await storeA.FindCustomerLinkAsync("eshop:x", CancellationToken.None))!;
        var b = (await storeB.FindCustomerLinkAsync("eshop:x", CancellationToken.None))!;
        Assert.True(a.TryTakeOver(now, TimeSpan.FromMinutes(2)));
        Assert.True(b.TryTakeOver(now, TimeSpan.FromMinutes(2)));

        Assert.True(await storeA.TryUpdateAsync(a, CancellationToken.None));
        Assert.False(await storeB.TryUpdateAsync(b, CancellationToken.None));
    }
}
