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
        builder.Property(c => c.NewId).IsRequired().HasMaxLength(64);
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64);
        builder.Property(c => c.Status).IsRequired().HasMaxLength(16);
        builder.Property(c => c.FirstName).HasMaxLength(128);
        builder.Property(c => c.LastName).HasMaxLength(128);
        builder.Property(c => c.Email).HasMaxLength(256);
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.HasKey(b => b.Id);
        builder.Property(b => b.Id).HasMaxLength(32);
        builder.Property(b => b.UserName).IsRequired().HasMaxLength(256);
        builder.Property(b => b.Kind).IsRequired().HasMaxLength(16);
        builder.Property(b => b.MindbodyClientId).IsRequired().HasMaxLength(64);
        builder.Property(b => b.ClaimKey).IsRequired().HasMaxLength(450);
        builder.Property(b => b.Status).IsRequired().HasMaxLength(16);
        builder.Property(b => b.ConcurrencyStamp).IsConcurrencyToken();
        builder.HasIndex(b => b.UserName);
    }
}

public class StudioBookingClaimConfiguration : IEntityTypeConfiguration<StudioBookingClaim>
{
    public void Configure(EntityTypeBuilder<StudioBookingClaim> builder)
    {
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key).HasMaxLength(450);
        builder.Property(c => c.BookingId).IsRequired().HasMaxLength(32);
    }
}
