using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests;

public class SubscriptionIdempotencyStoreTests
{
    private static DbContextOptions<CatalogContext> CreateOptions(string databaseName, InMemoryDatabaseRoot root, params IInterceptor[] interceptors) =>
        new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(databaseName, root).AddInterceptors(interceptors).Options;

    [Fact]
    public async Task StartedAndCompletedOperationsPersistAcrossInstances()
    {
        var options = CreateOptions(Guid.NewGuid().ToString(), new InMemoryDatabaseRoot());
        var first = new SubscriptionIdempotencyStore(options);
        var second = new SubscriptionIdempotencyStore(options);
        var ct = CancellationToken.None;

        Assert.Null(await first.GetAsync("customer:abc", ct));
        Assert.False(await first.CompleteAsync("customer:abc", 1, ct));
        Assert.True(await first.TryStartAsync("customer:abc", ct));
        Assert.False(await second.TryStartAsync("customer:abc", ct));
        Assert.Equal(new SubscriptionIdempotencyResult("customer:abc", SubscriptionIdempotencyStatus.Started, null), await second.GetAsync("customer:abc", ct));
        Assert.True(await second.TryStartAsync("subscription:abc", ct));
        Assert.True(await second.TryStartAsync("customer:ABC", ct));
        Assert.True(await second.CompleteAsync("customer:abc", 123L, ct));
        Assert.False(await first.CompleteAsync("customer:abc", 456L, ct));
        Assert.False(await first.TryStartAsync("customer:abc", ct));
        Assert.Equal(new SubscriptionIdempotencyResult("customer:abc", SubscriptionIdempotencyStatus.Completed, 123L), await first.GetAsync("customer:abc", ct));
    }

    [Fact]
    public async Task ConcurrentStartsHaveExactlyOneWinner()
    {
        var options = CreateOptions(Guid.NewGuid().ToString(), new InMemoryDatabaseRoot());
        using var gate = new ManualResetEventSlim();
        var tasks = Enumerable.Range(0, 40).Select(_ => Task.Run(async () =>
        {
            gate.Wait();
            return await new SubscriptionIdempotencyStore(options).TryStartAsync("subscription:race", CancellationToken.None);
        })).ToArray();
        gate.Set();
        var results = await Task.WhenAll(tasks);
        Assert.Single(results.Where(result => result));
    }

    [Fact]
    public async Task ConcurrentCompletionsCannotOverwriteTheWinner()
    {
        var name = Guid.NewGuid().ToString();
        var root = new InMemoryDatabaseRoot();
        var options = CreateOptions(name, root);
        var store = new SubscriptionIdempotencyStore(options);
        Assert.True(await store.TryStartAsync("subscription:race", CancellationToken.None));
        var barrier = new SaveBarrier();
        var concurrentOptions = CreateOptions(name, root, barrier);
        var tasks = new[] { 12L, 34L }.Select(id => Task.Run(async () =>
            (id, success: await new SubscriptionIdempotencyStore(concurrentOptions).CompleteAsync("subscription:race", id, CancellationToken.None)))).ToArray();
        var results = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));
        var winner = Assert.Single(results.Where(result => result.success));
        Assert.Equal(winner.id, (await store.GetAsync("subscription:race", CancellationToken.None))!.RemoteId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("key ")]
    public async Task RejectsInvalidKeys(string key)
    {
        var store = new SubscriptionIdempotencyStore(CreateOptions(Guid.NewGuid().ToString(), new InMemoryDatabaseRoot()));
        await Assert.ThrowsAsync<ArgumentException>(() => store.TryStartAsync(key, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => store.GetAsync(key, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => store.CompleteAsync(key, 1, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => store.TryStartAsync(new string('x', 201), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentNullException>(() => store.TryStartAsync(null!, CancellationToken.None));
    }

    [Fact]
    public async Task PreservesCancellationAndUnrelatedDatabaseFailures()
    {
        var name = Guid.NewGuid().ToString();
        var root = new InMemoryDatabaseRoot();
        var options = CreateOptions(name, root, new FailureInterceptor());
        var store = new SubscriptionIdempotencyStore(options);
        await Assert.ThrowsAsync<DbUpdateException>(() => store.TryStartAsync("key", CancellationToken.None));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.TryStartAsync("key", cancellation.Token));
    }

    [Fact]
    public void SqlMigrationOnlyCreatesTheIdempotencyTable()
    {
        var options = new DbContextOptionsBuilder<CatalogContext>()
            .UseSqlServer("Server=localhost;Database=NotConnected;Trusted_Connection=True;TrustServerCertificate=True").Options;
        using var context = new CatalogContext(options);
        var sql = context.GetService<IMigrator>().GenerateScript("20211231093753_FixShipToAddress", "20261225065310_AddSubscriptionIdempotency");
        Assert.Contains("CREATE TABLE [SubscriptionIdempotencyOperations]", sql);
        Assert.Contains("PK_SubscriptionIdempotencyOperations", sql);
        Assert.Contains("Latin1_General_100_BIN2", sql);
        Assert.Contains("CK_SubscriptionIdempotencyOperations_State", sql);
        Assert.DoesNotContain("ALTER TABLE [Orders]", sql);
        Assert.DoesNotContain("ALTER TABLE [Catalog]", sql);
    }

    private sealed class SaveBarrier : SaveChangesInterceptor
    {
        private int _arrivals;
        private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _arrivals) == 2) _ready.TrySetResult(true);
            await _ready.Task.WaitAsync(cancellationToken);
            return result;
        }
    }

    private sealed class FailureInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            throw new DbUpdateException("Unrelated database failure");
    }
}
