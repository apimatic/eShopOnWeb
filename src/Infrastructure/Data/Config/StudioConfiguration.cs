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
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64).IsRequired();
        builder.Property(c => c.State).HasMaxLength(16).IsRequired();
        builder.Property(c => c.Attempt).IsConcurrencyToken();
        builder.HasIndex(c => c.MindbodyClientId).IsUnique();
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.ToTable("StudioBookings");
        builder.HasKey(b => b.Key);
        builder.Property(b => b.Key).HasMaxLength(256);
        builder.Property(b => b.UserName).HasMaxLength(256).IsRequired();
        builder.Property(b => b.MindbodyClientId).HasMaxLength(64).IsRequired();
        builder.Property(b => b.Kind).HasMaxLength(16).IsRequired();
        builder.Property(b => b.State).HasMaxLength(16).IsRequired();
        builder.Property(b => b.Source).HasMaxLength(16).IsRequired();
        builder.Property(b => b.Attempt).IsConcurrencyToken();
        builder.HasIndex(b => new { b.Kind, b.BookingId });
    }
}

public class StudioCancellationConfiguration : IEntityTypeConfiguration<StudioCancellation>
{
    public void Configure(EntityTypeBuilder<StudioCancellation> builder)
    {
        builder.ToTable("StudioCancellations");
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key).HasMaxLength(64);
        builder.Property(c => c.UserName).HasMaxLength(256).IsRequired();
        builder.Property(c => c.State).HasMaxLength(16).IsRequired();
        builder.Property(c => c.Attempt).IsConcurrencyToken();
    }
}
