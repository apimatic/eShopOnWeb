using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

[DbContext(typeof(BillingContext))]
public sealed class BillingContextModelSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder modelBuilder)
    {
        modelBuilder.HasAnnotation("ProductVersion", "8.0.2");
        modelBuilder.Entity("Microsoft.eShopWeb.PublicApi.Subscriptions.CustomerAttempt", entity =>
        {
            entity.Property<string>("UserId").HasMaxLength(128).HasColumnType("nvarchar(128)");
            entity.Property<string>("Reference").IsRequired().HasMaxLength(128).HasColumnType("nvarchar(128)");
            entity.HasKey("UserId");
            entity.ToTable("CustomerAttempts");
        });
        modelBuilder.Entity("Microsoft.eShopWeb.PublicApi.Subscriptions.SubscriptionAttempt", entity =>
        {
            entity.Property<string>("UserId").HasMaxLength(128).HasColumnType("nvarchar(128)");
            entity.Property<string>("ProductHandle").HasMaxLength(128).HasColumnType("nvarchar(128)");
            entity.Property<string>("Reference").IsRequired().HasMaxLength(128).HasColumnType("nvarchar(128)");
            entity.HasKey("UserId", "ProductHandle");
            entity.ToTable("SubscriptionAttempts");
        });
    }
}
