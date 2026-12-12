using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

public class SubscriptionEnrollmentStoreTests
{
    private readonly InMemoryDatabaseRoot _root = new();
    private readonly string _dbName = "Claims-" + Guid.NewGuid();

    private CatalogContext NewContext() =>
        new(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(_dbName, _root).Options);

    private static SubscriptionEnrollment Claim(string reference) =>
        new("demouser@microsoft.com", "eshop-pro", reference, DateTimeOffset.UtcNow);

    [Fact]
    public async Task SecondClaimForTheSameUser_IsRefusedByThePrimaryKey()
    {
        // Pins what the in-memory provider raises on a duplicate key (the store maps it to `false`).
        Assert.True(await new SubscriptionEnrollmentStore(NewContext()).TryClaimAsync(Claim("ref-1"), CancellationToken.None));
        Assert.False(await new SubscriptionEnrollmentStore(NewContext()).TryClaimAsync(Claim("ref-2"), CancellationToken.None));

        using var check = NewContext();
        Assert.Equal("ref-1", check.SubscriptionEnrollments.Single().SubscriptionReference);
    }

    [Fact]
    public async Task ConcurrentClaims_ExactlyOneWins()
    {
        var attempts = Enumerable.Range(0, 16)
            .Select(i => Task.Run(() => new SubscriptionEnrollmentStore(NewContext()).TryClaimAsync(Claim("ref-" + i), CancellationToken.None)))
            .ToArray();

        var results = await Task.WhenAll(attempts);

        Assert.Equal(1, results.Count(won => won));
    }

    [Fact]
    public async Task ReleasedClaim_CanBeTakenAgain_AndDoubleReleaseIsHarmless()
    {
        var context = NewContext();
        var store = new SubscriptionEnrollmentStore(context);
        var claim = Claim("ref-1");
        Assert.True(await store.TryClaimAsync(claim, CancellationToken.None));

        var loaded = await new SubscriptionEnrollmentStore(NewContext()).GetAsync(claim.UserKey, CancellationToken.None);
        await new SubscriptionEnrollmentStore(NewContext()).ReleaseAsync(loaded!, CancellationToken.None);
        await new SubscriptionEnrollmentStore(NewContext()).ReleaseAsync(loaded!, CancellationToken.None);

        Assert.True(await new SubscriptionEnrollmentStore(NewContext()).TryClaimAsync(Claim("ref-2"), CancellationToken.None));
    }
}
