using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientLinkConfiguration : IEntityTypeConfiguration<StudioClientLink>
{
    public void Configure(EntityTypeBuilder<StudioClientLink> builder)
    {
        builder.ToTable("StudioClientLinks");
        builder.HasKey(l => l.UserName);
        builder.Property(l => l.UserName).HasMaxLength(256);
        builder.Property(l => l.State).HasMaxLength(16).IsRequired();
        builder.Property(l => l.MindbodyClientId).HasMaxLength(64);
        builder.Property(l => l.UpdatedAt).IsConcurrencyToken();
    }
}

public class StudioBookingClaimConfiguration : IEntityTypeConfiguration<StudioBookingClaim>
{
    public void Configure(EntityTypeBuilder<StudioBookingClaim> builder)
    {
        builder.ToTable("StudioBookingClaims");
        builder.HasKey(c => new { c.UserName, c.Kind, c.TargetKey });
        builder.Property(c => c.UserName).HasMaxLength(256);
        builder.Property(c => c.Kind).HasMaxLength(32);
        builder.Property(c => c.TargetKey).HasMaxLength(128);
        builder.Property(c => c.State).HasMaxLength(16).IsRequired();
        builder.Property(c => c.OwnerClientId).HasMaxLength(64);
        builder.Property(c => c.UpdatedAt).IsConcurrencyToken();
    }
}
