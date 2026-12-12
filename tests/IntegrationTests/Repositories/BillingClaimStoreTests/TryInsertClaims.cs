using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Repositories.BillingClaimStoreTests;

public class TryInsertClaims
{
    private readonly DbContextOptions<CatalogContext> _dbOptions = new DbContextOptionsBuilder<CatalogContext>()
        .UseInMemoryDatabase(databaseName: $"BillingClaims-{Guid.NewGuid():N}")
        .Options;

    private BillingClaimStore NewStore() => new(new CatalogContext(_dbOptions));

    [Fact]
    public async Task SecondClaimForTheSameSubscriptionKeyIsRefused()
    {
        var now = DateTimeOffset.UtcNow;

        Assert.True(await NewStore().TryInsertSubscriptionClaimAsync(new SubscriptionClaim("ref-plan", "ref", "plan", now)));
        Assert.False(await NewStore().TryInsertSubscriptionClaimAsync(new SubscriptionClaim("ref-plan", "ref", "plan", now)));
    }

    [Fact]
    public async Task ConcurrentClaimsForTheSameCustomerAdmitExactlyOne()
    {
        var now = DateTimeOffset.UtcNow;

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            Task.Run(() => NewStore().TryInsertCustomerLinkAsync(new BillingCustomerLink("eshop-abc", "user@example.test", now)))));

        Assert.Equal(1, results.Count(admitted => admitted));
    }

    [Fact]
    public async Task ReleasedClaimCanBeTakenAgain()
    {
        var now = DateTimeOffset.UtcNow;
        var store = NewStore();
        Assert.True(await store.TryInsertSubscriptionClaimAsync(new SubscriptionClaim("k", "ref", "plan", now)));

        await store.DeleteSubscriptionClaimAsync("k");

        Assert.True(await NewStore().TryInsertSubscriptionClaimAsync(new SubscriptionClaim("k", "ref", "plan", now)));
    }

    [Fact]
    public async Task RecordedResultIsReadBack()
    {
        var now = DateTimeOffset.UtcNow;
        var store = NewStore();
        var claim = new SubscriptionClaim("k2", "ref", "plan", now);
        await store.TryInsertSubscriptionClaimAsync(claim);

        claim.MarkCreated(42, "active", now);
        await store.UpdateSubscriptionClaimAsync(claim);

        var read = await NewStore().GetSubscriptionClaimAsync("k2");
        Assert.Equal(BillingClaimStatus.Created, read!.Status);
        Assert.Equal(42, read.BillingSubscriptionId);
    }
}
