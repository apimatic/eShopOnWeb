using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientLinkConfiguration : IEntityTypeConfiguration<StudioClientLink>
{
    public void Configure(EntityTypeBuilder<StudioClientLink> builder)
    {
        builder.HasKey(x => x.UserKey);
        builder.Property(x => x.UserKey).HasMaxLength(256);
        builder.Property(x => x.State).IsRequired().HasMaxLength(20);
        builder.Property(x => x.MindbodyClientId).HasMaxLength(64);
    }
}

public class StudioBookingClaimConfiguration : IEntityTypeConfiguration<StudioBookingClaim>
{
    public void Configure(EntityTypeBuilder<StudioBookingClaim> builder)
    {
        builder.HasKey(x => x.ClaimKey);
        builder.Property(x => x.ClaimKey).HasMaxLength(200);
        builder.Property(x => x.Kind).IsRequired().HasMaxLength(20);
        builder.Property(x => x.State).IsRequired().HasMaxLength(20);
        builder.Property(x => x.UserKey).HasMaxLength(256);
        builder.Property(x => x.MindbodyClientId).HasMaxLength(64);
        builder.HasIndex(x => x.BookingId);
    }
}
