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
        builder.Property(c => c.Status).HasMaxLength(16).IsRequired();
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64);
        builder.Property(c => c.Email).HasMaxLength(256);
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.HasKey(b => b.ClaimKey);
        builder.Property(b => b.ClaimKey).HasMaxLength(400);
        builder.Property(b => b.Kind).HasMaxLength(8).IsRequired();
        builder.Property(b => b.UserName).HasMaxLength(256).IsRequired();
        builder.Property(b => b.Status).HasMaxLength(16).IsRequired();
        builder.HasIndex(b => new { b.UserName, b.Kind, b.MindbodyBookingId });
    }
}

public class StudioCancellationConfiguration : IEntityTypeConfiguration<StudioCancellation>
{
    public void Configure(EntityTypeBuilder<StudioCancellation> builder)
    {
        builder.HasKey(c => c.BookingKey);
        builder.Property(c => c.BookingKey).HasMaxLength(64);
        builder.Property(c => c.UserName).HasMaxLength(256).IsRequired();
        builder.Property(c => c.Status).HasMaxLength(16).IsRequired();
    }
}
