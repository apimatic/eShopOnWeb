using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BasketAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data;

public class CatalogContext : DbContext
{
    #pragma warning disable CS8618 // Required by Entity Framework
    public CatalogContext(DbContextOptions<CatalogContext> options) : base(options) {}

    public DbSet<Basket> Baskets { get; set; }
    public DbSet<CatalogItem> CatalogItems { get; set; }
    public DbSet<CatalogBrand> CatalogBrands { get; set; }
    public DbSet<CatalogType> CatalogTypes { get; set; }
    public DbSet<Order> Orders { get; set; }
    public DbSet<OrderItem> OrderItems { get; set; }
    public DbSet<BasketItem> BasketItems { get; set; }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.ApplyConfigurationsFromAssembly(Assembly.GetExecutingAssembly());
        builder.Entity<Microsoft.eShopWeb.Infrastructure.Billing.BillingClaim>(claim =>
        {
            claim.ToTable("BillingClaims");
            claim.HasKey(x => x.Reference);
            claim.Property(x => x.Reference).HasMaxLength(80).ValueGeneratedNever();
            claim.Property(x => x.Scope).HasMaxLength(64);
            claim.Property(x => x.CustomerReference).HasMaxLength(80);
            claim.Property(x => x.PlanHandle).HasMaxLength(255);
            claim.HasIndex(x => new { x.Scope, x.ProviderId, x.NextCheckAt });
            claim.HasIndex(x => new { x.Scope, x.CustomerReference });
        });
    }
}
