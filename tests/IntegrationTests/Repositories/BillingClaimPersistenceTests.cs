using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.eShopWeb.Infrastructure.Data;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Repositories;

public class BillingClaimPersistenceTests
{
    [Fact]
    public async Task DuplicateIdsAcrossContextsHaveOnlyOneWinner()
    {
        var options = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<bool> TryClaimAsync()
        {
            await using var context = new CatalogContext(options);
            context.Claims.Add(new Claim
            {
                Id = "customer:user:reference",
                Kind = "customer",
                UserId = "user",
                Reference = "reference",
                State = "pending",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await start.Task;
            try
            {
                await context.SaveChangesAsync();
                return true;
            }
            catch (ArgumentException)
            {
                // EF's InMemory provider reports duplicate keys as ArgumentException.
                return false;
            }
        }

        var first = TryClaimAsync();
        var second = TryClaimAsync();
        start.SetResult(true);
        var results = await Task.WhenAll(first, second);

        Assert.Single(results.Where(result => result));
        await using var verify = new CatalogContext(options);
        Assert.Single(await verify.Claims.ToListAsync());
    }

    [Fact]
    public async Task ClaimCanBeUpdatedAndReadFromAnotherContext()
    {
        var options = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var createdAt = DateTimeOffset.UtcNow;
        await using (var context = new CatalogContext(options))
        {
            context.Claims.Add(new Claim
            {
                Id = "subscription:user:reference",
                Kind = "subscription",
                UserId = "user",
                Reference = "reference",
                ProductHandle = "plan",
                CustomerId = 123,
                State = "pending",
                CreatedAt = createdAt,
                UpdatedAt = createdAt
            });
            await context.SaveChangesAsync();
        }

        var updatedAt = createdAt.AddMinutes(1);
        await using (var context = new CatalogContext(options))
        {
            var claim = await context.Claims.SingleAsync();
            claim.ProviderId = 456;
            claim.State = "completed";
            claim.UpdatedAt = updatedAt;
            await context.SaveChangesAsync();
        }

        await using var verify = new CatalogContext(options);
        var saved = await verify.Claims.SingleAsync();
        Assert.Equal("subscription", saved.Kind);
        Assert.Equal("plan", saved.ProductHandle);
        Assert.Equal(123, saved.CustomerId);
        Assert.Equal(456, saved.ProviderId);
        Assert.Equal("completed", saved.State);
        Assert.Equal(createdAt, saved.CreatedAt);
        Assert.Equal(updatedAt, saved.UpdatedAt);
    }

    [Fact]
    public void SqlServerMigrationCreatesAClaimPrimaryKey()
    {
        var options = new DbContextOptionsBuilder<CatalogContext>()
            .UseSqlServer("Server=localhost;Database=MigrationTest;User Id=test;Password=unused;TrustServerCertificate=True")
            .Options;
        using var context = new CatalogContext(options);
        var script = context.GetService<IMigrator>().GenerateScript(
            "20211231093753_FixShipToAddress", "20261225060904_AddBillingClaims");

        Assert.Contains("CREATE TABLE [Claims]", script);
        Assert.Contains("CONSTRAINT [PK_Claims] PRIMARY KEY ([Id])", script);
        Assert.DoesNotContain("ALTER TABLE [Orders]", script);
    }
}
