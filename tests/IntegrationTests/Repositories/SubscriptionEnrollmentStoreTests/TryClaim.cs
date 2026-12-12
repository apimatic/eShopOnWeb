using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Repositories.SubscriptionEnrollmentStoreTests;

public class TryClaim
{
    private readonly DbContextOptions<CatalogContext> _dbOptions = new DbContextOptionsBuilder<CatalogContext>()
        .UseInMemoryDatabase(databaseName: $"Enrollments-{Guid.NewGuid()}")
        .Options;

    private static SubscriptionEnrollment NewClaim(string userKey) =>
        SubscriptionEnrollment.Claim(userKey, "eshop-" + userKey, "eshop-sub-" + userKey, "eshop-pro", DateTimeOffset.UtcNow);

    [Fact]
    public async Task SecondClaimForSameUserIsRefusedByPrimaryKey()
    {
        // Separate contexts, as two separate requests would have.
        await using var first = new CatalogContext(_dbOptions);
        await using var second = new CatalogContext(_dbOptions);

        Assert.True(await new SubscriptionEnrollmentStore(first).TryClaimAsync(NewClaim("a@x.test"), CancellationToken.None));
        Assert.False(await new SubscriptionEnrollmentStore(second).TryClaimAsync(NewClaim("a@x.test"), CancellationToken.None));
    }

    [Fact]
    public async Task ConcurrentClaimsForSameUserAdmitExactlyOne()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            await using var db = new CatalogContext(_dbOptions);
            return await new SubscriptionEnrollmentStore(db).TryClaimAsync(NewClaim("race@x.test"), CancellationToken.None);
        }));

        Assert.Equal(1, results.Count(r => r));
    }

    [Fact]
    public async Task ReleasedClaimCanBeTakenAgain()
    {
        await using var db = new CatalogContext(_dbOptions);
        var store = new SubscriptionEnrollmentStore(db);
        var claim = NewClaim("b@x.test");
        Assert.True(await store.TryClaimAsync(claim, CancellationToken.None));

        await store.ReleaseAsync(claim, CancellationToken.None);

        await using var other = new CatalogContext(_dbOptions);
        Assert.True(await new SubscriptionEnrollmentStore(other).TryClaimAsync(NewClaim("b@x.test"), CancellationToken.None));
    }

    [Fact]
    public async Task ClaimsForDifferentUsersAreIndependent()
    {
        await using var db = new CatalogContext(_dbOptions);
        var store = new SubscriptionEnrollmentStore(db);

        Assert.True(await store.TryClaimAsync(NewClaim("c@x.test"), CancellationToken.None));
        Assert.True(await store.TryClaimAsync(NewClaim("d@x.test"), CancellationToken.None));
    }
}
