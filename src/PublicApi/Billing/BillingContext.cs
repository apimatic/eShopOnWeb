using System;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Brand of a plan (a Maxio product); Maxio products have no brand member.</summary>
public class PlanBrand
{
    public int MaxioProductId { get; set; }
    public int CatalogBrandId { get; set; }
}

/// <summary>Claim taken before a Maxio write so a second concurrent request is refused (primary key).</summary>
public class MaxioWriteClaim
{
    public string ClaimKey { get; set; } = "";
    public DateTime ClaimedAtUtc { get; set; }
}

public class BillingContext : DbContext
{
    public BillingContext(DbContextOptions<BillingContext> options) : base(options) { }

    public DbSet<PlanBrand> PlanBrands => Set<PlanBrand>();
    public DbSet<MaxioWriteClaim> WriteClaims => Set<MaxioWriteClaim>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<PlanBrand>(e =>
        {
            e.ToTable("BillingPlanBrand");
            e.HasKey(x => x.MaxioProductId);
            e.Property(x => x.MaxioProductId).ValueGeneratedNever();
        });
        b.Entity<MaxioWriteClaim>(e =>
        {
            e.ToTable("BillingWriteClaim");
            e.HasKey(x => x.ClaimKey);
            e.Property(x => x.ClaimKey).HasMaxLength(200);
        });
    }

    /// <summary>Creates the two tables when missing (works for SQL Server and the in-memory provider).</summary>
    public async Task EnsureTablesAsync()
    {
        if (Database.IsRelational())
        {
            await Database.ExecuteSqlRawAsync(
                "IF OBJECT_ID(N'dbo.BillingPlanBrand', N'U') IS NULL CREATE TABLE dbo.BillingPlanBrand (MaxioProductId int NOT NULL PRIMARY KEY, CatalogBrandId int NOT NULL);");
            await Database.ExecuteSqlRawAsync(
                "IF OBJECT_ID(N'dbo.BillingWriteClaim', N'U') IS NULL CREATE TABLE dbo.BillingWriteClaim (ClaimKey nvarchar(200) NOT NULL PRIMARY KEY, ClaimedAtUtc datetime2 NOT NULL);");
        }
        else
        {
            await Database.EnsureCreatedAsync();
        }
    }
}
