using System;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Repositories.BillingClaimStoreTests;

/// <summary>
/// The duplicate-subscribe guard rests on two refusals by the store itself (not on a read before the write):
/// the primary key refuses a second claim, and the concurrency stamp refuses a second take-over.
/// Each "caller" here has its own DbContext, as concurrent requests do.
/// </summary>
public class ClaimRefusals
{
    private readonly DbContextOptions<CatalogContext> _options = new DbContextOptionsBuilder<CatalogContext>()
        .UseInMemoryDatabase(databaseName: $"BillingClaims-{Guid.NewGuid():N}")
        .Options;

    private BillingClaimStore NewCaller() => new(new CatalogContext(_options));

    [Fact]
    public async Task SecondSubscriptionClaimForTheSameUserAndPlan_IsRefusedByThePrimaryKey()
    {
        var now = DateTimeOffset.UtcNow;

        Assert.True(await NewCaller().TryInsertAsync(new SubscriptionClaim("user-1", "eshop-pro", now)));
        Assert.False(await NewCaller().TryInsertAsync(new SubscriptionClaim("user-1", "eshop-pro", now)));

        // A different plan, or a different user, is a different claim.
        Assert.True(await NewCaller().TryInsertAsync(new SubscriptionClaim("user-1", "basic-plan", now)));
        Assert.True(await NewCaller().TryInsertAsync(new SubscriptionClaim("user-2", "eshop-pro", now)));
    }

    [Fact]
    public async Task SecondCustomerClaimForTheSameUser_IsRefusedByThePrimaryKey()
    {
        var now = DateTimeOffset.UtcNow;

        Assert.True(await NewCaller().TryInsertAsync(new BillingCustomerClaim("user-1", now)));
        Assert.False(await NewCaller().TryInsertAsync(new BillingCustomerClaim("user-1", now)));
    }

    [Fact]
    public async Task TwoCallersTakingOverTheSameUnknownClaim_OnlyOneWins()
    {
        var now = DateTimeOffset.UtcNow;
        var setup = NewCaller();
        var claim = new SubscriptionClaim("user-1", "eshop-pro", now);
        Assert.True(await setup.TryInsertAsync(claim));
        claim.MarkUnknown(now);
        Assert.True(await setup.TryUpdateAsync(claim));

        var a = NewCaller();
        var b = NewCaller();
        var seenByA = await a.GetSubscriptionClaimAsync("user-1", "eshop-pro");
        var seenByB = await b.GetSubscriptionClaimAsync("user-1", "eshop-pro");

        seenByA!.Reclaim(now);
        seenByB!.Reclaim(now);
        Assert.True(await a.TryUpdateAsync(seenByA));
        Assert.False(await b.TryUpdateAsync(seenByB));

        var stored = await NewCaller().GetSubscriptionClaimAsync("user-1", "eshop-pro");
        Assert.Equal(BillingClaimStatus.Pending, stored!.Status);
    }

    [Fact]
    public async Task ReleasedClaim_CanBeTakenAgain()
    {
        var now = DateTimeOffset.UtcNow;
        var caller = NewCaller();
        var claim = new SubscriptionClaim("user-1", "eshop-pro", now);
        Assert.True(await caller.TryInsertAsync(claim));

        Assert.True(await caller.TryRemoveAsync(claim));

        Assert.True(await NewCaller().TryInsertAsync(new SubscriptionClaim("user-1", "eshop-pro", now)));
    }

    [Fact]
    public void PendingClaim_IsAbandonedOnlyAfterItsLease()
    {
        var now = DateTimeOffset.UtcNow;
        var claim = new SubscriptionClaim("user-1", "eshop-pro", now);

        Assert.False(claim.IsAbandoned(now.AddSeconds(30), TimeSpan.FromMinutes(2)));
        Assert.True(claim.IsAbandoned(now.AddMinutes(3), TimeSpan.FromMinutes(2)));
    }
}
