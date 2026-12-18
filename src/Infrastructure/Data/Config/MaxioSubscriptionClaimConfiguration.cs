using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionBilling;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioSubscriptionClaimConfiguration : IEntityTypeConfiguration<MaxioSubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<MaxioSubscriptionClaim> builder)
    {
        builder.HasKey(x => x.ClaimKey);
        builder.Property(x => x.ClaimKey).IsRequired().HasMaxLength(200);
        builder.Property(x => x.UserName).IsRequired().HasMaxLength(320);
        builder.Property(x => x.PlanHandle).IsRequired().HasMaxLength(200);
        builder.Property(x => x.PlanName).IsRequired().HasMaxLength(200);
        builder.Property(x => x.Reference).IsRequired().HasMaxLength(200);
        builder.Property(x => x.Status).IsRequired().HasMaxLength(32);
        builder.Property(x => x.SubscriptionState).HasMaxLength(64);
        builder.HasIndex(x => new { x.UserName, x.Status });
    }
}
