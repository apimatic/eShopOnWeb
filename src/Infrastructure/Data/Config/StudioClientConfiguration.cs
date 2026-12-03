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
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.ToTable("StudioBookings");
        builder.HasKey(b => b.Key);
        builder.Property(b => b.Key).HasMaxLength(450);
        builder.Property(b => b.UserName).HasMaxLength(256).IsRequired();
        builder.Property(b => b.Kind).HasMaxLength(16).IsRequired();
        builder.Property(b => b.State).HasMaxLength(16).IsRequired().IsConcurrencyToken();
        builder.Property(b => b.MindbodyClientId).HasMaxLength(64).IsRequired();
        builder.Property(b => b.StartTime).HasMaxLength(40);
        builder.Property(b => b.EndTime).HasMaxLength(40);
        builder.Ignore(b => b.BookingId);
        builder.HasIndex(b => new { b.UserName, b.Kind, b.VisitId });
        builder.HasIndex(b => new { b.UserName, b.Kind, b.AppointmentId });
    }
}
