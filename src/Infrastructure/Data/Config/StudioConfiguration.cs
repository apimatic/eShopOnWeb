using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientLinkConfiguration : IEntityTypeConfiguration<StudioClientLink>
{
    public void Configure(EntityTypeBuilder<StudioClientLink> builder)
    {
        builder.HasKey(l => l.UserName);
        builder.Property(l => l.UserName).HasMaxLength(256);
        builder.Property(l => l.Status).IsRequired().HasMaxLength(16).IsConcurrencyToken();
        builder.Property(l => l.MindbodyClientId).HasMaxLength(64);
        builder.Property(l => l.FirstName).HasMaxLength(128);
        builder.Property(l => l.LastName).HasMaxLength(128);
        builder.Property(l => l.Email).HasMaxLength(256);
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.HasKey(b => new { b.Owner, b.Kind, b.Key });
        builder.Property(b => b.Owner).HasMaxLength(256);
        builder.Property(b => b.Kind).HasMaxLength(16);
        builder.Property(b => b.Key).HasMaxLength(64);
        builder.Property(b => b.Status).IsRequired().HasMaxLength(16).IsConcurrencyToken();
        builder.Property(b => b.MindbodyClientId).IsRequired().HasMaxLength(64);
        builder.HasIndex(b => new { b.Owner, b.Kind, b.MindbodyId });
    }
}
