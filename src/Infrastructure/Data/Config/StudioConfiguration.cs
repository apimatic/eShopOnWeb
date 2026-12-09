using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.ToTable("StudioClients");
        builder.HasKey(c => c.UserName);
        builder.Property(c => c.UserName).HasMaxLength(256);
        builder.Property(c => c.Status).HasMaxLength(20).IsRequired();
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64);
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.ToTable("StudioBookings");
        builder.HasKey(b => new { b.Kind, b.UserName, b.NaturalKey });
        builder.Property(b => b.Kind).HasMaxLength(20);
        builder.Property(b => b.UserName).HasMaxLength(256);
        builder.Property(b => b.NaturalKey).HasMaxLength(128);
        builder.Property(b => b.Status).HasMaxLength(20).IsRequired();
        builder.Property(b => b.MindbodyClientId).HasMaxLength(64).IsRequired();
        builder.HasIndex(b => new { b.Kind, b.MindbodyBookingId });
    }
}

public class StudioCancelClaimConfiguration : IEntityTypeConfiguration<StudioCancelClaim>
{
    public void Configure(EntityTypeBuilder<StudioCancelClaim> builder)
    {
        builder.ToTable("StudioCancelClaims");
        builder.HasKey(c => new { c.Kind, c.MindbodyBookingId });
        builder.Property(c => c.Kind).HasMaxLength(20);
        builder.Property(c => c.Status).HasMaxLength(20).IsRequired();
    }
}
