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
    public DbSet<SubscriptionClaim> SubscriptionClaims { get; set; }
    public DbSet<PlanClaim> PlanClaims { get; set; }
    public DbSet<BrandFamilyClaim> BrandFamilyClaims { get; set; }
    public DbSet<CurrencyPriceClaim> CurrencyPriceClaims { get; set; }
    public DbSet<SubscriptionOpClaim> SubscriptionOpClaims { get; set; }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.ApplyConfigurationsFromAssembly(Assembly.GetExecutingAssembly());
        builder.Entity<SubscriptionClaim>().HasKey(c => new { c.ShopperRef, c.ProductId });
        builder.Entity<SubscriptionClaim>().Property(c => c.ShopperRef).HasMaxLength(256);
        builder.Entity<PlanClaim>().HasKey(c => new { c.BrandId, c.NormalizedName });
        builder.Entity<PlanClaim>().Property(c => c.NormalizedName).HasMaxLength(256);
        builder.Entity<BrandFamilyClaim>().HasKey(c => c.BrandId);
        builder.Entity<BrandFamilyClaim>().Property(c => c.BrandId).ValueGeneratedNever();
        builder.Entity<CurrencyPriceClaim>().HasKey(c => new { c.ProductId, c.Currency });
        builder.Entity<CurrencyPriceClaim>().Property(c => c.Currency).HasMaxLength(8);
        builder.Entity<SubscriptionOpClaim>().HasKey(c => c.SubscriptionId);
        builder.Entity<SubscriptionOpClaim>().Property(c => c.SubscriptionId).ValueGeneratedNever();
    }
}
