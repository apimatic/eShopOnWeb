using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientLinkConfiguration : IEntityTypeConfiguration<StudioClientLink>
{
    public void Configure(EntityTypeBuilder<StudioClientLink> builder)
    {
        builder.HasKey(x => x.CallerKey);
        builder.Property(x => x.CallerKey).HasMaxLength(256);
        builder.Property(x => x.MindbodyClientId).HasMaxLength(64).IsRequired();
        builder.Property(x => x.State).HasMaxLength(16).IsRequired();
    }
}

public class StudioBookingClaimConfiguration : IEntityTypeConfiguration<StudioBookingClaim>
{
    public void Configure(EntityTypeBuilder<StudioBookingClaim> builder)
    {
        builder.HasKey(x => new { x.ClientKey, x.Kind, x.TargetKey, x.Generation });
        builder.Property(x => x.ClientKey).HasMaxLength(64);
        builder.Property(x => x.Kind).HasMaxLength(16);
        builder.Property(x => x.TargetKey).HasMaxLength(128);
        builder.Property(x => x.State).HasMaxLength(16).IsRequired();
        builder.Property(x => x.ExternalId).HasMaxLength(64).IsRequired();
    }
}

public class StudioCancelClaimConfiguration : IEntityTypeConfiguration<StudioCancelClaim>
{
    public void Configure(EntityTypeBuilder<StudioCancelClaim> builder)
    {
        builder.HasKey(x => new { x.Kind, x.MindbodyBookingId });
        builder.Property(x => x.Kind).HasMaxLength(16);
        builder.Property(x => x.State).HasMaxLength(16).IsRequired();
    }
}
