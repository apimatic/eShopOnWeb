using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests;

public class BillingClaimStoreTests
{
    private static DbContextOptions<AppIdentityDbContext> Options() =>
        new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

    [Fact]
    public async Task ClaimsPersistAcrossContextsAndDuplicatesDetach()
    {
        var options = Options();
        await using var first = new AppIdentityDbContext(options);
        var firstStore = new BillingClaimStore(first);
        var original = Claim("id");
        original.CollectionMethod = "remittance";
        Assert.True(await firstStore.TryCreateAsync(original, default));
        Assert.False(await firstStore.TryCreateAsync(Claim("id"), default));
        Assert.Empty(first.ChangeTracker.Entries<BillingClaim>());

        await using var second = new AppIdentityDbContext(options);
        var store = new BillingClaimStore(second);
        var duplicate = Claim("id");
        Assert.False(await store.TryCreateAsync(duplicate, default));
        Assert.Equal(EntityState.Detached, second.Entry(duplicate).State);
        var stored = await store.GetAsync("id", default);
        Assert.Equal("reference", stored!.Reference);
        Assert.Equal("remittance", stored.CollectionMethod);
        Assert.Equal(original.AttemptId, stored.AttemptId);
        Assert.True(await store.TryCreateAsync(Claim("another"), default));
    }

    [Fact]
    public async Task ConcurrentContextsHaveOnlyOneWinner()
    {
        var options = Options();
        using var gate = new ManualResetEventSlim(false);
        var attempts = Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
        {
            await using var context = new AppIdentityDbContext(options);
            gate.Wait();
            return await new BillingClaimStore(context).TryCreateAsync(Claim("same"), default);
        })).ToArray();
        gate.Set();
        var results = await Task.WhenAll(attempts);
        Assert.Single(results.Where(x => x));
    }

    [Fact]
    public async Task CompletionAndDeletionArePersisted()
    {
        var options = Options();
        await using (var context = new AppIdentityDbContext(options))
        {
            var store = new BillingClaimStore(context);
            Assert.True(await store.TryCreateAsync(Claim("id"), default));
            await store.CompleteAsync("id", 42, default);
        }

        await using var second = new AppIdentityDbContext(options);
        var secondStore = new BillingClaimStore(second);
        var completed = await secondStore.GetAsync("id", default);
        Assert.Equal("Completed", completed!.State);
        Assert.Equal(42, completed.ProviderId);
        Assert.Empty(await secondStore.PendingAsync(default));
        await secondStore.DeleteAsync("id", default);
        Assert.NotNull(await secondStore.GetAsync("id", default));
        var pending = Claim("pending");
        Assert.True(await secondStore.TryCreateAsync(pending, default));
        await secondStore.DeleteAsync(pending.Id, pending.AttemptId, default);
        await secondStore.DeleteAsync("missing", default);
        Assert.Null(await secondStore.GetAsync("pending", default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => secondStore.CompleteAsync("missing", 1, default));
    }

    [Fact]
    public async Task FencingProtectsRecreatedAndCompletedClaims()
    {
        var options = Options();
        await using var context = new AppIdentityDbContext(options);
        var store = new BillingClaimStore(context);
        var old = Claim("id");
        Assert.True(await store.TryCreateAsync(old, default));
        await store.DeleteAsync(old.Id, old.AttemptId, default);
        var replacement = Claim("id");
        Assert.NotEqual(old.AttemptId, replacement.AttemptId);
        Assert.Equal(old.Reference, replacement.Reference);
        Assert.True(await store.TryCreateAsync(replacement, default));

        await store.DeleteAsync(old.Id, old.AttemptId, default);
        await store.TouchReconciledAsync(old.Id, old.AttemptId, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CompleteAsync(old.Id, old.AttemptId, 1, default));
        var stillPending = await store.GetAsync("id", default);
        Assert.Equal(replacement.AttemptId, stillPending!.AttemptId);
        Assert.Equal("Pending", stillPending.State);
        Assert.Null(stillPending.LastReconciledAt);
        await store.CompleteAsync(replacement.Id, replacement.AttemptId, 42, default);
        await store.CompleteAsync(replacement.Id, replacement.AttemptId, 42, default);
        await store.DeleteAsync(replacement.Id, replacement.AttemptId, default);
        Assert.Equal("Completed", (await store.GetAsync("id", default))!.State);
    }

    [Fact]
    public async Task ConcurrentCompletionAndRejectionCannotDeleteACompletedClaim()
    {
        var options = Options();
        await using var setup = new AppIdentityDbContext(options);
        var claim = Claim("id");
        Assert.True(await new BillingClaimStore(setup).TryCreateAsync(claim, default));
        using var gate = new ManualResetEventSlim(false);
        var completion = Task.Run(async () =>
        {
            await using var context = new AppIdentityDbContext(options);
            gate.Wait();
            try
            {
                await new BillingClaimStore(context).CompleteAsync(claim.Id, claim.AttemptId, 42, default);
                return true;
            }
            catch (InvalidOperationException) { return false; }
        });
        var rejection = Task.Run(async () =>
        {
            await using var context = new AppIdentityDbContext(options);
            gate.Wait();
            await new BillingClaimStore(context).DeleteAsync(claim.Id, claim.AttemptId, default);
        });
        gate.Set();
        var completed = await completion;
        await rejection;
        await using var verify = new AppIdentityDbContext(options);
        var current = await new BillingClaimStore(verify).GetAsync("id", default);
        if (completed)
        {
            Assert.NotNull(current);
            Assert.Equal("Completed", current!.State);
            Assert.Equal(42, current.ProviderId);
        }
        else Assert.Null(current);
    }

    [Fact]
    public async Task PendingIsOrderedFilteredAndBounded()
    {
        var options = Options();
        await using var context = new AppIdentityDbContext(options);
        var timestamp = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        for (var i = BillingClaimStore.PendingBatchSize; i >= 0; i--)
        {
            var claim = Claim(i.ToString("D3"));
            claim.CreatedAt = timestamp;
            context.BillingClaims.Add(claim);
        }
        var completed = Claim("completed");
        completed.CreatedAt = timestamp.AddDays(-1);
        completed.State = "Completed";
        context.BillingClaims.Add(completed);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var result = await new BillingClaimStore(context).PendingAsync(default);
        Assert.Equal(BillingClaimStore.PendingBatchSize, result.Count);
        Assert.Equal("000", result[0].Id);
        Assert.Equal((BillingClaimStore.PendingBatchSize - 1).ToString("D3"), result[^1].Id);
        Assert.All(result, c => Assert.Equal("Pending", c.State));

        var store = new BillingClaimStore(context);
        foreach (var claim in result.Take(20))
            await store.TouchReconciledAsync(claim.Id, default);
        await using var nextContext = new AppIdentityDbContext(options);
        var nextBatch = await new BillingClaimStore(nextContext).PendingAsync(default);
        Assert.Equal("020", nextBatch[0].Id);
        Assert.Contains(nextBatch, c => c.Id == BillingClaimStore.PendingBatchSize.ToString("D3"));
        Assert.NotNull((await new BillingClaimStore(nextContext).GetAsync("000", default))!.LastReconciledAt);
    }

    [Fact]
    public async Task UnrelatedArgumentExceptionsPropagateAndDetach()
    {
        await using var context = new FailingContext(Options());
        var claim = Claim("id");
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => new BillingClaimStore(context).TryCreateAsync(claim, default));
        Assert.Equal("unrelated", ex.Message);
        Assert.Equal(EntityState.Detached, context.Entry(claim).State);
    }

    [Fact]
    public void MigrationGeneratesSqlServerClaimTableAndPrimaryKey()
    {
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseSqlServer("Server=localhost;Database=MigrationTest;User Id=unused;Password=unused;TrustServerCertificate=True")
            .Options;
        using var context = new AppIdentityDbContext(options);
        Assert.False(context.Database.HasPendingModelChanges());
        var script = context.GetService<IMigrator>().GenerateScript("20201202111612_InitialIdentityModel", "20261225000000_AddBillingClaims");
        Assert.Contains("CREATE TABLE [BillingClaims]", script);
        Assert.Contains("CONSTRAINT [PK_BillingClaims] PRIMARY KEY ([Id])", script);
        Assert.Contains("[CreatedAt] datetimeoffset NOT NULL", script);
        Assert.Contains("[AttemptId] uniqueidentifier NOT NULL", script);
        Assert.Contains("[CollectionMethod] nvarchar(32) NULL", script);
        Assert.Contains("[LastReconciledAt] datetimeoffset NULL", script);
        Assert.Contains("CREATE INDEX [IX_BillingClaims_State_LastReconciledAt_CreatedAt]", script);
        Assert.DoesNotContain("IDENTITY", script, StringComparison.OrdinalIgnoreCase);
    }

    private static BillingClaim Claim(string id) => new()
    {
        Id = id, UserId = "user", Kind = "Customer", Reference = "reference", State = "Pending", CreatedAt = DateTimeOffset.UtcNow
    };

    private sealed class FailingContext : AppIdentityDbContext
    {
        public FailingContext(DbContextOptions<AppIdentityDbContext> options) : base(options) { }
        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            throw new ArgumentException("unrelated");
    }
}
