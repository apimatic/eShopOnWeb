using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientLinkConfiguration : IEntityTypeConfiguration<StudioClientLink>
{
    public void Configure(EntityTypeBuilder<StudioClientLink> b)
    {
        b.HasKey(x => x.UserId);
        b.Property(x => x.UserId).HasMaxLength(450);
        b.Property(x => x.State).HasMaxLength(20).IsRequired();
        b.Property(x => x.FirstName).HasMaxLength(100);
        b.Property(x => x.LastName).HasMaxLength(100);
        b.Property(x => x.Email).HasMaxLength(256);
        b.Property(x => x.MindbodyClientId).HasMaxLength(100);
        b.Property(x => x.Version).IsConcurrencyToken();
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> b)
    {
        b.HasKey(x => new { x.BookingKey, x.Generation });
        b.Property(x => x.BookingKey).HasMaxLength(200);
        b.HasIndex(x => x.Id).IsUnique();
        b.Property(x => x.Kind).HasMaxLength(20).IsRequired();
        b.Property(x => x.OwnerUserId).HasMaxLength(450).IsRequired();
        b.Property(x => x.ClientId).HasMaxLength(100);
        b.Property(x => x.State).HasMaxLength(20).IsRequired();
        b.Property(x => x.Version).IsConcurrencyToken();
    }
}

public class StudioBookingCancelConfiguration : IEntityTypeConfiguration<StudioBookingCancel>
{
    public void Configure(EntityTypeBuilder<StudioBookingCancel> b)
    {
        b.HasKey(x => x.BookingId);
        b.Property(x => x.State).HasMaxLength(20).IsRequired();
        b.Property(x => x.Version).IsConcurrencyToken();
    }
}
