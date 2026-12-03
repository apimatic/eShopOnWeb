using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.HasKey(c => c.UserName);
        builder.Property(c => c.UserName).HasMaxLength(256);
        builder.Property(c => c.MindbodyClientId).IsRequired().HasMaxLength(64);
        builder.Property(c => c.Status).IsRequired().HasMaxLength(16);
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.HasKey(b => new { b.ShopperUserName, b.Kind, b.ResourceKey, b.Generation });
        builder.Property(b => b.ShopperUserName).HasMaxLength(256);
        builder.Property(b => b.Kind).HasMaxLength(16);
        builder.Property(b => b.ResourceKey).HasMaxLength(128);
        builder.Property(b => b.Status).IsRequired().HasMaxLength(16);
        builder.Property(b => b.MindbodyClientId).IsRequired().HasMaxLength(64);
        builder.Property(b => b.PartnerExternalId).IsRequired().HasMaxLength(64);
        builder.HasIndex(b => new { b.ShopperUserName, b.Kind, b.ProviderBookingId });
    }
}

public class StudioCancellationConfiguration : IEntityTypeConfiguration<StudioCancellation>
{
    public void Configure(EntityTypeBuilder<StudioCancellation> builder)
    {
        builder.HasKey(b => new { b.ShopperUserName, b.Kind, b.ResourceKey, b.Generation });
        builder.Property(b => b.ShopperUserName).HasMaxLength(256);
        builder.Property(b => b.Kind).HasMaxLength(16);
        builder.Property(b => b.ResourceKey).HasMaxLength(128);
        builder.Property(b => b.Status).IsRequired().HasMaxLength(16);
    }
}
