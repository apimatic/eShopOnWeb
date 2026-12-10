using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.HasKey(c => c.ShopperKey);
        builder.Property(c => c.ShopperKey).HasMaxLength(256);
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64);
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.HasKey(b => b.ClaimKey);
        builder.Property(b => b.ClaimKey).HasMaxLength(128);
        builder.Property(b => b.ShopperKey).HasMaxLength(256).IsRequired();
        builder.HasIndex(b => b.ShopperKey);
    }
}

public class StudioCancellationConfiguration : IEntityTypeConfiguration<StudioCancellation>
{
    public void Configure(EntityTypeBuilder<StudioCancellation> builder)
    {
        builder.HasKey(c => c.CancelKey);
        builder.Property(c => c.CancelKey).HasMaxLength(64);
        builder.Property(c => c.ShopperKey).HasMaxLength(256).IsRequired();
    }
}
