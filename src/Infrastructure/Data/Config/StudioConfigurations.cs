using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.HasKey(c => c.IdentityKey);
        builder.Property(c => c.IdentityKey).HasMaxLength(256);
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64);
        builder.Property(c => c.Version).IsConcurrencyToken();
    }
}

public class StudioClassBookingConfiguration : IEntityTypeConfiguration<StudioClassBooking>
{
    public void Configure(EntityTypeBuilder<StudioClassBooking> builder)
    {
        builder.HasKey(b => new { b.IdentityKey, b.MindbodyClassId });
        builder.Property(b => b.IdentityKey).HasMaxLength(256);
        builder.Property(b => b.BookingId).HasMaxLength(64).IsRequired();
        builder.Property(b => b.MindbodyClientId).HasMaxLength(64).IsRequired();
        builder.HasIndex(b => b.BookingId).IsUnique();
        builder.Property(b => b.Version).IsConcurrencyToken();
    }
}

public class StudioAppointmentBookingConfiguration : IEntityTypeConfiguration<StudioAppointmentBooking>
{
    public void Configure(EntityTypeBuilder<StudioAppointmentBooking> builder)
    {
        builder.HasKey(b => new { b.IdentityKey, b.SessionTypeId, b.StartUtc });
        builder.Property(b => b.IdentityKey).HasMaxLength(256);
        builder.Property(b => b.BookingId).HasMaxLength(64).IsRequired();
        builder.Property(b => b.MindbodyClientId).HasMaxLength(64).IsRequired();
        builder.HasIndex(b => b.BookingId).IsUnique();
        builder.Property(b => b.Version).IsConcurrencyToken();
    }
}
