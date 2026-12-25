using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests;

public class SubscriptionOperationLedgerTests
{
    private static DbContextOptions<CatalogContext> InMemoryOptions() =>
        new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

    [Fact]
    public async Task Concurrent_claims_have_one_winner_and_completed_result_is_persistent()
    {
        var options = InMemoryOptions();
        var claims = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => Task.Run(async () =>
        {
            await using var context = new CatalogContext(options);
            return await new SubscriptionOperationLedger(context).ClaimAsync("site", "user", "product");
        })));

        var winner = Assert.Single(claims.Where(x => x.Acquired));
        Assert.All(claims, x => Assert.Equal(winner.Operation.Id, x.Operation.Id));
        await using (var context = new CatalogContext(options))
            await new SubscriptionOperationLedger(context).CompleteAsync(winner.Operation.Id, "remote-1");

        await using var nextContext = new CatalogContext(options);
        var ledger = new SubscriptionOperationLedger(nextContext);
        var duplicate = await ledger.ClaimAsync("site", "user", "product");
        Assert.False(duplicate.Acquired);
        Assert.Equal(SubscriptionOperationStatus.Completed, duplicate.Operation.Status);
        Assert.Equal("remote-1", duplicate.Operation.RemoteSubscriptionId);
        await ledger.CompleteAsync(winner.Operation.Id, "remote-1");
        await Assert.ThrowsAsync<InvalidOperationException>(() => ledger.CompleteAsync(winner.Operation.Id, "different"));
    }

    [Fact]
    public async Task Pending_and_unknown_are_never_reclaimed_and_keys_are_independent()
    {
        var options = InMemoryOptions();
        await using var context = new CatalogContext(options);
        var ledger = new SubscriptionOperationLedger(context);
        var claim = await ledger.ClaimAsync("site", "user", "product");
        Assert.True(claim.Acquired);
        Assert.False((await ledger.ClaimAsync("site", "user", "product")).Acquired);
        await ledger.MarkOutcomeUnknownAsync(claim.Operation.Id);
        Assert.Equal(SubscriptionOperationStatus.OutcomeUnknown, (await ledger.GetAsync("site", "user", "product")).Status);
        Assert.False((await ledger.ClaimAsync("site", "user", "product")).Acquired);
        Assert.True((await ledger.ClaimAsync("other", "user", "product")).Acquired);
        Assert.True((await ledger.ClaimAsync("site", "other", "product")).Acquired);
        Assert.True((await ledger.ClaimAsync("site", "user", "other")).Acquired);
        await ledger.CompleteAsync(claim.Operation.Id, "confirmed");
        await ledger.MarkOutcomeUnknownAsync(claim.Operation.Id);
        Assert.Equal(SubscriptionOperationStatus.Completed, (await ledger.GetAsync("site", "user", "product")).Status);
    }

    [Fact]
    public async Task Sql_claim_rejects_ambient_transaction_before_connecting()
    {
        var options = new DbContextOptionsBuilder<CatalogContext>().UseSqlServer("Server=localhost;Database=unused;Trusted_Connection=True;TrustServerCertificate=True").Options;
        await using var context = new CatalogContext(options);
        using var transaction = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
        await Assert.ThrowsAsync<InvalidOperationException>(() => new SubscriptionOperationLedger(context).ClaimAsync("site", "user", "product"));
    }

    [Fact]
    public void Sql_server_migration_includes_unique_index()
    {
        var options = new DbContextOptionsBuilder<CatalogContext>().UseSqlServer("Server=localhost;Database=unused;Trusted_Connection=True;TrustServerCertificate=True").Options;
        using var context = new CatalogContext(options);
        var snapshot = context.GetService<IMigrationsAssembly>().ModelSnapshot.Model;
        var initialized = context.GetService<Microsoft.EntityFrameworkCore.Infrastructure.IModelRuntimeInitializer>().Initialize(snapshot);
        var target = context.GetService<Microsoft.EntityFrameworkCore.Metadata.IDesignTimeModel>().Model;
        var changes = context.GetService<IMigrationsModelDiffer>().GetDifferences(initialized.GetRelationalModel(), target.GetRelationalModel());
        // The pre-existing catalog snapshot has unrelated EF-version drift.
        Assert.DoesNotContain(changes, x => x is Microsoft.EntityFrameworkCore.Migrations.Operations.ColumnOperation c && c.Table == "SubscriptionOperations");
        var script = context.GetService<IMigrator>().GenerateScript();
        Assert.Contains("CREATE TABLE [SubscriptionOperations]", script);
        Assert.Contains("CREATE UNIQUE INDEX [IX_SubscriptionOperations_Site_IdentityUserId_ProductHandle]", script);
    }
}
