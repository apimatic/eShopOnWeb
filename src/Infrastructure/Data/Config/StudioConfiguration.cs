using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientLinkConfiguration : IEntityTypeConfiguration<StudioClientLink>
{
    public void Configure(EntityTypeBuilder<StudioClientLink> builder)
    {
        builder.HasKey(x => x.Username);
        builder.Property(x => x.Username).HasMaxLength(256);
        builder.Property(x => x.Reference).IsRequired().HasMaxLength(64);
        builder.Property(x => x.State).IsRequired().HasMaxLength(16);
        builder.Property(x => x.MindbodyClientId).HasMaxLength(64);
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.HasKey(x => new { x.Username, x.Kind, x.TargetKey });
        builder.Property(x => x.Username).HasMaxLength(256);
        builder.Property(x => x.Kind).HasMaxLength(8);
        builder.Property(x => x.TargetKey).HasMaxLength(64);
        builder.Property(x => x.State).IsRequired().HasMaxLength(16);
        builder.Property(x => x.Reference).IsRequired().HasMaxLength(64);
        builder.Property(x => x.ClientId).HasMaxLength(64);
        builder.HasIndex(x => new { x.Kind, x.BookingId });
    }
}

public class StudioCancellationConfiguration : IEntityTypeConfiguration<StudioCancellation>
{
    public void Configure(EntityTypeBuilder<StudioCancellation> builder)
    {
        builder.HasKey(x => new { x.Kind, x.BookingId });
        builder.Property(x => x.Kind).HasMaxLength(8);
        builder.Property(x => x.State).IsRequired().HasMaxLength(16);
    }
}
