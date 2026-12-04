using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;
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
    public DbSet<MaxioPlan> MaxioPlans { get; set; }
    public DbSet<MaxioShopperCustomer> MaxioShopperCustomers { get; set; }
    public DbSet<MaxioSubscriptionClaim> MaxioSubscriptionClaims { get; set; }
    public DbSet<MaxioFamilyClaim> MaxioFamilyClaims { get; set; }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.ApplyConfigurationsFromAssembly(Assembly.GetExecutingAssembly());
        builder.Entity<MaxioPlan>().HasKey(p => p.Handle);
        builder.Entity<MaxioShopperCustomer>().HasKey(c => c.Shopper);
        builder.Entity<MaxioSubscriptionClaim>().HasKey(c => new { c.Shopper, c.PlanHandle });
        builder.Entity<MaxioFamilyClaim>().HasKey(c => c.Key);
    }
}
