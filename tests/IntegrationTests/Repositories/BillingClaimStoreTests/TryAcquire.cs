using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Repositories.BillingClaimStoreTests;

public class TryAcquire
{
    private readonly EfBillingClaimStore _store;

    public TryAcquire()
    {
        var database = Guid.NewGuid().ToString();
        var services = new ServiceCollection()
            .AddDbContext<CatalogContext>(options => options.UseInMemoryDatabase(database))
            .BuildServiceProvider();
        _store = new EfBillingClaimStore(services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);
    }

    [Fact]
    public async Task GrantsANewClaimToOnlyOneOfManyCallers()
    {
        var leases = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => _store.TryAcquireAsync("key"))));

        Assert.Single(leases, lease => lease is not null);
    }

    [Fact]
    public async Task GrantsASettledClaimToOnlyOneOfManyCallers()
    {
        var first = await _store.TryAcquireAsync("key");
        await _store.SettleAsync(first!, BillingClaimStatus.Completed);

        var leases = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => _store.TryAcquireAsync("key"))));

        var winner = Assert.Single(leases, lease => lease is not null);
        Assert.Equal(BillingClaimStatus.Completed, winner!.PreviousStatus);
    }

    [Fact]
    public async Task CanBeTakenAgainOnceReleased()
    {
        var first = await _store.TryAcquireAsync("key");
        await _store.ReleaseAsync(first!);

        var second = await _store.TryAcquireAsync("key");

        Assert.NotNull(second);
        Assert.Null(second.PreviousStatus);
    }
}
