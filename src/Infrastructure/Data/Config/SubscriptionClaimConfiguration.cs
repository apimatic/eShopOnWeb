using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        builder.HasKey(c => new { c.OwnerKey, c.Kind, c.TargetKey });
        builder.Property(c => c.OwnerKey).HasMaxLength(200);
        builder.Property(c => c.Kind).HasMaxLength(10);
        builder.Property(c => c.TargetKey).HasMaxLength(200);
        builder.Property(c => c.ClaimId).IsRequired().HasMaxLength(32);
    }
}
