using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionBilling;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        builder.HasKey(c => new { c.UserId, c.PlanHandle });
        builder.Property(c => c.UserId).IsRequired().HasMaxLength(256);
        builder.Property(c => c.PlanHandle).IsRequired().HasMaxLength(255);
        builder.Property(c => c.Reference).IsRequired().HasMaxLength(255);
        builder.Property(c => c.Status).IsRequired();
        builder.HasIndex(c => c.Reference).IsUnique();
    }
}
