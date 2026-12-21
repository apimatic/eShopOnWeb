using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        builder.ToTable("SubscriptionClaims");
        builder.HasKey(c => new { c.BuyerId, c.ProductFamilyHandle });
        builder.Property(c => c.BuyerId).IsRequired().HasMaxLength(450);
        builder.Property(c => c.ProductFamilyHandle).IsRequired().HasMaxLength(200);
        builder.Property(c => c.PlanHandle).IsRequired().HasMaxLength(200);
        builder.Property(c => c.Status).IsRequired().HasMaxLength(20);
    }
}
