using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.Infrastructure.Data.Studio;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientLinkConfiguration : IEntityTypeConfiguration<StudioClientLink>
{
    public void Configure(EntityTypeBuilder<StudioClientLink> builder)
    {
        builder.HasKey(l => l.UserName);
        builder.Property(l => l.UserName).HasMaxLength(256);
        builder.Property(l => l.MindbodyClientId).IsRequired().HasMaxLength(100);
    }
}

public class StudioOperationClaimConfiguration : IEntityTypeConfiguration<StudioOperationClaim>
{
    public void Configure(EntityTypeBuilder<StudioOperationClaim> builder)
    {
        builder.HasKey(c => c.ClaimKey);
        builder.Property(c => c.ClaimKey).HasMaxLength(450);
        builder.Property(c => c.Kind).IsRequired().HasMaxLength(40);
        builder.Property(c => c.UserName).IsRequired().HasMaxLength(256);
        builder.Property(c => c.State).IsRequired().HasMaxLength(20);
        builder.HasIndex(c => c.BookingId);
    }
}
