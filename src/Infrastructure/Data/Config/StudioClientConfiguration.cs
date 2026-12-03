using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.ToTable("StudioClients");
        builder.HasKey(c => c.UserName);
        builder.Property(c => c.UserName).HasMaxLength(256).IsRequired();
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64);
        builder.Property(c => c.FirstName).HasMaxLength(128).IsRequired();
        builder.Property(c => c.LastName).HasMaxLength(128).IsRequired();
        builder.Property(c => c.Email).HasMaxLength(256).IsRequired();
        builder.Property(c => c.Status).HasMaxLength(16).IsRequired();
        // an existing studio client is adopted by at most one eShop user
        builder.HasIndex(c => c.MindbodyClientId).IsUnique().HasFilter(null);
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.ToTable("StudioBookings");
        builder.HasKey(b => b.BookingKey);
        builder.Property(b => b.BookingKey).HasMaxLength(300).IsRequired();
        builder.Property(b => b.Kind).HasMaxLength(16).IsRequired();
        builder.Property(b => b.UserName).HasMaxLength(256).IsRequired();
        builder.Property(b => b.MindbodyClientId).HasMaxLength(64).IsRequired();
        builder.Property(b => b.Status).HasMaxLength(16).IsRequired();
        builder.Property(b => b.StartLocal).HasMaxLength(40);
        builder.Property(b => b.EndLocal).HasMaxLength(40);
        builder.Property(b => b.StartTime).HasMaxLength(40);
        builder.Property(b => b.EndTime).HasMaxLength(40);
        builder.Property(b => b.Name).HasMaxLength(256);
        builder.Property(b => b.StaffName).HasMaxLength(256);
        builder.Property(b => b.Generation).IsConcurrencyToken();
        builder.HasIndex(b => new { b.UserName, b.Kind, b.MindbodyBookingId });
    }
}
