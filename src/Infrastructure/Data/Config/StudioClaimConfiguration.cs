using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientClaimConfiguration : IEntityTypeConfiguration<StudioClientClaim>
{
    public void Configure(EntityTypeBuilder<StudioClientClaim> builder)
    {
        builder.ToTable("StudioClientClaims");
        builder.HasKey(c => c.ShopperId);
        builder.Property(c => c.ShopperId).HasMaxLength(256);
        builder.Property(c => c.State).HasMaxLength(20).IsRequired();
        builder.Property(c => c.MindbodyClientId).HasMaxLength(50);
        builder.Property(c => c.NewId).HasMaxLength(50).IsRequired();
    }
}

public class StudioBookingClaimConfiguration : IEntityTypeConfiguration<StudioBookingClaim>
{
    public void Configure(EntityTypeBuilder<StudioBookingClaim> builder)
    {
        builder.ToTable("StudioBookingClaims");
        builder.HasKey(c => c.BookingKey);
        builder.Property(c => c.BookingKey).HasMaxLength(400);
        builder.Property(c => c.State).HasMaxLength(20).IsRequired();
        builder.Property(c => c.OwnerShopperId).HasMaxLength(256).IsRequired();
        builder.Property(c => c.Kind).HasMaxLength(10).IsRequired();
        builder.HasIndex(c => new { c.OwnerShopperId, c.Kind, c.MindbodyBookingId });
    }
}

public class StudioCancelClaimConfiguration : IEntityTypeConfiguration<StudioCancelClaim>
{
    public void Configure(EntityTypeBuilder<StudioCancelClaim> builder)
    {
        builder.ToTable("StudioCancelClaims");
        builder.HasKey(c => new { c.Kind, c.BookingId });
        builder.Property(c => c.Kind).HasMaxLength(10);
        builder.Property(c => c.State).HasMaxLength(20).IsRequired();
        builder.Property(c => c.OwnerShopperId).HasMaxLength(256).IsRequired();
    }
}
