using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.HasKey(c => c.UserName);
        builder.Property(c => c.UserName).HasMaxLength(256);
        builder.Property(c => c.Status).IsRequired().HasMaxLength(20);
        builder.Property(c => c.NewId).IsRequired().HasMaxLength(20);
        builder.Property(c => c.MindbodyClientId).HasMaxLength(50);
        builder.Property(c => c.Email).HasMaxLength(256);
        builder.Property(c => c.FirstName).HasMaxLength(128);
        builder.Property(c => c.LastName).HasMaxLength(128);
        builder.HasIndex(c => c.NewId).IsUnique();
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.HasKey(b => new { b.ClaimKey, b.Generation });
        builder.Property(b => b.ClaimKey).HasMaxLength(300);
        builder.Property(b => b.UserName).IsRequired().HasMaxLength(256);
        builder.Property(b => b.Kind).IsRequired().HasMaxLength(20);
        builder.Property(b => b.MindbodyClientId).HasMaxLength(50);
        builder.Property(b => b.LocalDate).HasMaxLength(10);
        builder.Property(b => b.Status).IsRequired().HasMaxLength(20);
        builder.Property(b => b.Version).IsRequired().HasMaxLength(32).IsConcurrencyToken();
        builder.HasIndex(b => new { b.UserName, b.Kind, b.ProviderBookingId });
    }
}
