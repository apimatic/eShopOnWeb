using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionClaimStoreTest
{
    [TestMethod]
    public async Task RefusesASecondClaimEvenWhenTheFirstIsReleasedStraightAway()
    {
        using var api = new SubscriptionApi();
        api.CreateApiClient();

        // Many rounds of claim-and-release race the refused inserts against the winner's release.
        for (var round = 0; round < 50; round++)
        {
            var key = $"race:{Guid.NewGuid():N}";
            var holders = 0;
            var overlapped = false;

            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
            {
                using var scope = api.Services.CreateScope();
                var store = scope.ServiceProvider.GetRequiredService<ISubscriptionClaimStore>();
                var claim = new SubscriptionClaim(key, key);
                if (!await store.TryAddAsync(claim)) return;

                if (System.Threading.Interlocked.Increment(ref holders) > 1) overlapped = true;
                System.Threading.Interlocked.Decrement(ref holders);
                await store.ReleaseAsync(claim);
            })));

            Assert.IsFalse(overlapped);
        }
    }

    [TestMethod]
    public async Task OnlyOneRequestCanTakeOverAClaim()
    {
        using var api = new SubscriptionApi();
        api.CreateApiClient();
        using var scope = api.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<ISubscriptionClaimStore>();
        var key = $"takeover:{Guid.NewGuid():N}";
        Assert.IsTrue(await store.TryAddAsync(new SubscriptionClaim(key, "first")));

        var one = await store.FindAsync(key);
        var other = await store.FindAsync(key);
        one!.Restart("second");
        other!.Restart("third");

        Assert.IsTrue(await store.TryUpdateAsync(one));
        Assert.IsFalse(await store.TryUpdateAsync(other));
        Assert.AreEqual("second", (await store.FindAsync(key))!.ProviderReference);
    }
}
