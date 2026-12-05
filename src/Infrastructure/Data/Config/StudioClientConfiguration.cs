using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.ToTable("StudioClients");
        builder.HasKey(c => c.Username);
        builder.Property(c => c.Username).HasMaxLength(256);
        builder.Property(c => c.State).IsRequired().HasMaxLength(16);
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64);
        builder.Property(c => c.Version).IsConcurrencyToken();
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.ToTable("StudioBookings");
        builder.HasKey(b => new { b.Username, b.Kind, b.TargetKey });
        builder.Property(b => b.Username).HasMaxLength(256);
        builder.Property(b => b.Kind).HasMaxLength(16);
        builder.Property(b => b.TargetKey).HasMaxLength(128);
        builder.Property(b => b.State).IsRequired().HasMaxLength(16);
        builder.Property(b => b.ClientId).HasMaxLength(64);
        builder.Property(b => b.Version).IsConcurrencyToken();
        builder.HasIndex(b => new { b.Username, b.Kind, b.MindbodyBookingId });
    }
}
