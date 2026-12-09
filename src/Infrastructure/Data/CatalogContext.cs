using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BasketAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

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
    public DbSet<StudioClientLink> StudioClientLinks { get; set; }
    public DbSet<StudioClaim> StudioClaims { get; set; }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.ApplyConfigurationsFromAssembly(Assembly.GetExecutingAssembly());

        builder.Entity<StudioClientLink>(b =>
        {
            b.HasKey(l => l.IdentityKey);
            b.Property(l => l.IdentityKey).HasMaxLength(256);
            b.Property(l => l.MindbodyClientId).HasMaxLength(64);
            b.Property(l => l.Status).HasMaxLength(16);
        });
        builder.Entity<StudioClaim>(b =>
        {
            b.HasKey(c => c.Key);
            b.Property(c => c.Key).HasMaxLength(450);
            b.Property(c => c.Kind).HasMaxLength(16);
            b.Property(c => c.Status).HasMaxLength(16);
            b.Property(c => c.OwnerIdentity).HasMaxLength(256);
            b.Property(c => c.MindbodyClientId).HasMaxLength(64);
            b.HasIndex(c => new { c.Kind, c.ProviderBookingId });
        });
    }
}
