using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        builder.HasKey(c => c.UserKey);
        builder.Property(c => c.UserKey).HasMaxLength(256).ValueGeneratedNever();
        builder.Property(c => c.PlanHandle).IsRequired().HasMaxLength(256);
        builder.Property(c => c.SubscriptionReference).IsRequired().HasMaxLength(100);
        builder.Property(c => c.ClaimToken).IsConcurrencyToken();
    }
}
