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
        builder.Property(c => c.State).HasMaxLength(20).IsRequired();
        builder.Property(c => c.MindbodyClientId).HasMaxLength(50);
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.HasKey(b => b.Key);
        builder.Property(b => b.Key).HasMaxLength(400);
        builder.HasIndex(b => b.BookingId).IsUnique();
        builder.Property(b => b.Kind).HasMaxLength(20).IsRequired();
        builder.Property(b => b.OwnerUserName).HasMaxLength(256).IsRequired();
        builder.Property(b => b.State).HasMaxLength(20).IsRequired();
        builder.Property(b => b.MindbodyClientId).HasMaxLength(50);
    }
}

public class StudioBookingCancellationConfiguration : IEntityTypeConfiguration<StudioBookingCancellation>
{
    public void Configure(EntityTypeBuilder<StudioBookingCancellation> builder)
    {
        builder.HasKey(c => c.BookingId);
        builder.Property(c => c.State).HasMaxLength(20).IsRequired();
    }
}
