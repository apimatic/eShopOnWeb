using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        builder.HasKey(c => new { c.UserId, c.PlanHandle });
        builder.Property(c => c.UserId).HasMaxLength(256).IsRequired();
        builder.Property(c => c.PlanHandle).HasMaxLength(256).IsRequired();
        builder.Property(c => c.State).HasMaxLength(32).IsRequired();
        builder.ToTable("SubscriptionClaims");
    }
}
