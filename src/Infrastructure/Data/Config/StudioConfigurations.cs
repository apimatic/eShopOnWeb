using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.ToTable("StudioClients");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).HasMaxLength(256).IsRequired();
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64).IsRequired();
        builder.Property(c => c.Email).HasMaxLength(256);
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.ToTable("StudioBookings");
        builder.HasKey(b => b.Id);
        builder.Property(b => b.Id).HasMaxLength(64).IsRequired();
        builder.Property(b => b.StudioClientId).HasMaxLength(256).IsRequired();
        builder.Property(b => b.Kind).HasMaxLength(32).IsRequired();
        builder.Property(b => b.ProviderBookingId).HasMaxLength(64).IsRequired();
        builder.Property(b => b.Status).HasMaxLength(32).IsRequired();
        builder.HasIndex(b => b.StudioClientId);
    }
}

public class StudioBookingClaimConfiguration : IEntityTypeConfiguration<StudioBookingClaim>
{
    public void Configure(EntityTypeBuilder<StudioBookingClaim> builder)
    {
        builder.ToTable("StudioBookingClaims");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).HasMaxLength(400).IsRequired();
        builder.Property(c => c.Status).HasMaxLength(32).IsRequired();
        builder.Property(c => c.StudioBookingId).HasMaxLength(64);
    }
}
