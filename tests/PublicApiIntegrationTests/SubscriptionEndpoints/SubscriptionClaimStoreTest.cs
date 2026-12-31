using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionClaimStoreTest
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    [TestMethod]
    public async Task OnlyOneCallerGetsAClaim()
    {
        using var api = new BillingApi();
        var store = api.Services.GetRequiredService<ISubscriptionClaimStore>();
        var key = Guid.NewGuid().ToString();

        var attempts = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => store.TryAcquireAsync(key, Lease, CancellationToken.None))));

        Assert.AreEqual(1, attempts.Count(a => a.Acquired));
    }

    [TestMethod]
    public async Task ReleasedAndExpiredClaimsCanBeTaken()
    {
        using var api = new BillingApi();
        var store = api.Services.GetRequiredService<ISubscriptionClaimStore>();
        var key = Guid.NewGuid().ToString();

        var first = await store.TryAcquireAsync(key, Lease, CancellationToken.None);
        await store.ReleaseAsync(key, first.OwnerToken, CancellationToken.None);
        var second = await store.TryAcquireAsync(key, Lease, CancellationToken.None);
        await store.MarkUnknownAsync(key, second.OwnerToken, CancellationToken.None);
        var blocked = await store.TryAcquireAsync(key, Lease, CancellationToken.None);
        var expired = await store.TryAcquireAsync(key, TimeSpan.Zero, CancellationToken.None);

        Assert.IsTrue(second.Acquired);
        Assert.IsFalse(blocked.Acquired);
        Assert.AreEqual(SubscriptionClaimStatus.Unknown, blocked.Status);
        Assert.IsTrue(expired.Acquired);
    }
}
