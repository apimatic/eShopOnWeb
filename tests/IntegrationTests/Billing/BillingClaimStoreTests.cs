#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

public class BillingClaimStoreTests
{
    private static readonly DateTimeOffset Later = DateTimeOffset.UtcNow.AddMinutes(1);

    [Fact]
    public async Task OnlyOneOfManyCanAddAClaim()
    {
        using var host = new BillingHost();

        var added = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(async () =>
        {
            var result = false;
            await host.WithClaimsAsync(async claims => result = await claims.TryAddAsync(new BillingClaim("key", Later)));
            return result;
        })));

        Assert.Single(added, a => a);
    }

    [Fact]
    public async Task RefusesChangesBasedOnAStaleRead()
    {
        using var host = new BillingHost();
        await host.WithClaimsAsync(async claims =>
        {
            await claims.TryAddAsync(new BillingClaim("key", Later));
            var first = await claims.GetAsync("key");
            var second = await claims.GetAsync("key");

            Assert.True(await claims.TryUpdateAsync(first!, c => c.Send("reference", Later)));
            Assert.False(await claims.TryUpdateAsync(second!, c => c.Start(Later)));
            Assert.False(await claims.TryRemoveAsync(second!));

            Assert.Equal("reference", (await claims.GetAsync("key"))!.ProviderReference);
            Assert.True(await claims.TryRemoveAsync(first!));
            Assert.Null(await claims.GetAsync("key"));
        });
    }
}
