using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BasketAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.Infrastructure.Data.MaxioBilling;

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
    public DbSet<MaxioCustomerClaim> MaxioCustomerClaims { get; set; }
    public DbSet<MaxioSubscriptionClaim> MaxioSubscriptionClaims { get; set; }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.ApplyConfigurationsFromAssembly(Assembly.GetExecutingAssembly());

        builder.Entity<MaxioCustomerClaim>(entity =>
        {
            entity.ToTable("MaxioCustomerClaims");
            entity.HasKey(claim => claim.UserId);
            entity.Property(claim => claim.UserId).HasMaxLength(128);
            entity.Property(claim => claim.Reference).HasMaxLength(96).IsRequired();
            entity.Property(claim => claim.State).HasMaxLength(16).IsRequired();
            entity.HasIndex(claim => claim.Reference).IsUnique();
            entity.HasIndex(claim => claim.State);
        });

        builder.Entity<MaxioSubscriptionClaim>(entity =>
        {
            entity.ToTable("MaxioSubscriptionClaims");
            entity.HasKey(claim => new { claim.UserId, claim.IdempotencyKeyHash });
            entity.Property(claim => claim.UserId).HasMaxLength(128);
            entity.Property(claim => claim.IdempotencyKeyHash).HasMaxLength(64);
            entity.Property(claim => claim.ProductHandle).HasMaxLength(255).IsRequired();
            entity.Property(claim => claim.Reference).HasMaxLength(96).IsRequired();
            entity.Property(claim => claim.State).HasMaxLength(16).IsRequired();
            entity.HasIndex(claim => claim.Reference).IsUnique();
            entity.HasIndex(claim => claim.State);
        });
    }
}
