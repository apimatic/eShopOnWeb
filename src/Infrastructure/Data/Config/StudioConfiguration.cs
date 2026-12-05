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
        builder.Property(c => c.State).HasMaxLength(16).IsRequired();
        builder.Property(c => c.NewId).HasMaxLength(32).IsRequired();
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64);
    }
}

public class StudioBookingClaimConfiguration : IEntityTypeConfiguration<StudioBookingClaim>
{
    public void Configure(EntityTypeBuilder<StudioBookingClaim> builder)
    {
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key).HasMaxLength(400);
        builder.Property(c => c.State).HasMaxLength(16).IsRequired();
        builder.Property(c => c.Kind).HasMaxLength(16).IsRequired();
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.HasKey(b => new { b.Kind, b.MindbodyId });
        builder.Property(b => b.Kind).HasMaxLength(16);
        builder.Property(b => b.Owner).HasMaxLength(256).IsRequired();
        builder.Property(b => b.MindbodyClientId).HasMaxLength(64).IsRequired();
    }
}
