using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class EfBillingClaimStoreTest
{
    private readonly string _database = Guid.NewGuid().ToString();
    private readonly BillingTestHost.ShiftedClock _clock = new();

    [TestMethod]
    public async Task GivesANewClaimToOneCallerOnly()
    {
        var claims = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => Task.Run(() => NewStore().TryAcquireAsync("ref", BillingClaimKind.Subscription))));

        Assert.AreEqual(1, claims.Count(c => c is not null));
    }

    [TestMethod]
    public async Task GivesAnAbandonedClaimToOneCallerOnlyAndIgnoresItsFormerOwner()
    {
        var former = await NewStore().TryAcquireAsync("ref", BillingClaimKind.Subscription);
        Assert.IsNull(await NewStore().TryAcquireAsync("ref", BillingClaimKind.Subscription));
        _clock.Shift = BillingClaim.Lease;

        var claims = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => Task.Run(() => NewStore().TryAcquireAsync("ref", BillingClaimKind.Subscription))));
        await NewStore().ReleaseAsync(former!);

        Assert.AreEqual(1, claims.Count(c => c is not null));
        Assert.AreEqual(BillingClaimState.Pending, await NewStore().GetStateAsync("ref", default));
    }

    private EfBillingClaimStore NewStore() => new(
        new CatalogContext(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(_database).Options), _clock);
}
