using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClaimConfiguration : IEntityTypeConfiguration<StudioClaim>
{
    public void Configure(EntityTypeBuilder<StudioClaim> b)
    {
        b.ToTable("StudioClaims");
        b.HasKey(x => x.Key);
        b.Property(x => x.Key).HasMaxLength(300);
        b.Property(x => x.Status).HasMaxLength(20).IsRequired();
    }
}

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> b)
    {
        b.ToTable("StudioClients");
        b.HasKey(x => x.UserName);
        b.Property(x => x.UserName).HasMaxLength(256);
        b.Property(x => x.MindbodyClientId).HasMaxLength(100).IsRequired();
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> b)
    {
        b.ToTable("StudioBookings");
        b.HasKey(x => new { x.Kind, x.BookingId });
        b.Property(x => x.Kind).HasMaxLength(20);
        b.Property(x => x.OwnerUserName).HasMaxLength(256).IsRequired();
        b.Property(x => x.ClaimKey).HasMaxLength(300).IsRequired();
        b.Property(x => x.MindbodyClientId).HasMaxLength(100).IsRequired();
    }
}
