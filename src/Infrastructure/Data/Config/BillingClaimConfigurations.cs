using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        builder.HasKey(c => new { c.ShopperKey, c.PlanHandle });
        builder.Property(c => c.ShopperKey).HasMaxLength(256);
        builder.Property(c => c.PlanHandle).HasMaxLength(200);
        builder.HasIndex(c => c.MaxioSubscriptionId);
    }
}

public class CustomerClaimConfiguration : IEntityTypeConfiguration<CustomerClaim>
{
    public void Configure(EntityTypeBuilder<CustomerClaim> builder)
    {
        builder.HasKey(c => c.ShopperKey);
        builder.Property(c => c.ShopperKey).HasMaxLength(256);
    }
}

public class PlanClaimConfiguration : IEntityTypeConfiguration<PlanClaim>
{
    public void Configure(EntityTypeBuilder<PlanClaim> builder)
    {
        builder.HasKey(c => new { c.BrandId, c.NameKey });
        builder.Property(c => c.NameKey).HasMaxLength(200);
    }
}

public class CurrencyPriceClaimConfiguration : IEntityTypeConfiguration<CurrencyPriceClaim>
{
    public void Configure(EntityTypeBuilder<CurrencyPriceClaim> builder)
    {
        builder.HasKey(c => new { c.ProductId, c.Currency });
        builder.Property(c => c.Currency).HasMaxLength(10);
    }
}
