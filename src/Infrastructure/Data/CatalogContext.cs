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
    public DbSet<MaxioSubscribeClaim> MaxioSubscribeClaims { get; set; }
    public DbSet<MaxioPlanClaim> MaxioPlanClaims { get; set; }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.ApplyConfigurationsFromAssembly(Assembly.GetExecutingAssembly());

        builder.Entity<MaxioSubscribeClaim>(e =>
        {
            e.HasKey(c => new { c.ShopperReference, c.PlanHandle });
            e.Property(c => c.ShopperReference).HasMaxLength(256);
            e.Property(c => c.PlanHandle).HasMaxLength(256);
        });
        builder.Entity<MaxioPlanClaim>(e =>
        {
            e.HasKey(c => new { c.CatalogBrandId, c.PlanName });
            e.Property(c => c.PlanName).HasMaxLength(256);
        });
    }
}
