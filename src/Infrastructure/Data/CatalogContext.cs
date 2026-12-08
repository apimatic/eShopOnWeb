using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BasketAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;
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
    public DbSet<MaxioCustomerLink> MaxioCustomerLinks { get; set; }
    public DbSet<SubscriptionOwnership> SubscriptionOwnerships { get; set; }
    public DbSet<PlanCreationClaim> PlanCreationClaims { get; set; }
    public DbSet<CurrencyPriceClaim> CurrencyPriceClaims { get; set; }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.ApplyConfigurationsFromAssembly(Assembly.GetExecutingAssembly());
        builder.Entity<MaxioCustomerLink>().HasKey(e => e.UserName);
        builder.Entity<SubscriptionOwnership>().HasKey(e => new { e.UserName, e.PlanHandle });
        builder.Entity<SubscriptionOwnership>().HasIndex(e => e.SubscriptionId);
        builder.Entity<PlanCreationClaim>().HasKey(e => e.Handle);
        builder.Entity<CurrencyPriceClaim>().HasKey(e => new { e.PlanId, e.Currency });
    }
}
