using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> b)
    {
        b.ToTable("StudioClients");
        b.HasKey(x => x.UserId);
        b.Property(x => x.UserId).HasMaxLength(450);
        b.Property(x => x.State).HasMaxLength(20).IsRequired();
        b.Property(x => x.MindbodyClientId).HasMaxLength(100);
    }
}

public class StudioClassBookingConfiguration : IEntityTypeConfiguration<StudioClassBooking>
{
    public void Configure(EntityTypeBuilder<StudioClassBooking> b)
    {
        b.ToTable("StudioClassBookings");
        b.HasKey(x => new { x.UserId, x.ClassId, x.Generation });
        b.Property(x => x.UserId).HasMaxLength(450);
        b.Property(x => x.State).HasMaxLength(20).IsRequired();
        b.Property(x => x.MindbodyClientId).HasMaxLength(100);
        b.HasIndex(x => x.VisitId);
    }
}

public class StudioAppointmentBookingConfiguration : IEntityTypeConfiguration<StudioAppointmentBooking>
{
    public void Configure(EntityTypeBuilder<StudioAppointmentBooking> b)
    {
        b.ToTable("StudioAppointmentBookings");
        b.HasKey(x => new { x.UserId, x.SessionTypeId, x.StartUtc, x.LocationId, x.Generation });
        b.Property(x => x.UserId).HasMaxLength(450);
        b.Property(x => x.State).HasMaxLength(20).IsRequired();
        b.Property(x => x.MindbodyClientId).HasMaxLength(100);
        b.Property(x => x.ClaimReference).HasMaxLength(100);
        b.HasIndex(x => x.AppointmentId);
    }
}
