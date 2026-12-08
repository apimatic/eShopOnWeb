using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.eShopWeb.Infrastructure.Data.Billing;

public class MaxioShopperLinkConfiguration : IEntityTypeConfiguration<MaxioShopperLink>
{
    public void Configure(EntityTypeBuilder<MaxioShopperLink> builder)
    {
        builder.HasKey(x => x.ShopperKey);
        builder.Property(x => x.ShopperKey).HasMaxLength(256);
    }
}

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        builder.HasKey(x => new { x.ShopperKey, x.PlanHandle });
        builder.Property(x => x.ShopperKey).HasMaxLength(256);
        builder.Property(x => x.PlanHandle).HasMaxLength(256);
        builder.Property(x => x.Reference).HasMaxLength(64).IsRequired();
    }
}

public class PlanBrandConfiguration : IEntityTypeConfiguration<PlanBrand>
{
    public void Configure(EntityTypeBuilder<PlanBrand> builder)
    {
        builder.HasKey(x => x.PlanKey);
        builder.Property(x => x.PlanKey).HasMaxLength(256);
        builder.Property(x => x.Handle).HasMaxLength(256);
    }
}
