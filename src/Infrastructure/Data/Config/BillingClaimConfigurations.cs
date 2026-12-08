using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingClaims;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        builder.HasKey(c => new { c.UserName, c.PlanHandle });
        builder.Property(c => c.UserName).HasMaxLength(256);
        builder.Property(c => c.PlanHandle).HasMaxLength(256);
        builder.Property(c => c.MaxioReference).HasMaxLength(100).IsRequired();
    }
}

public class MaxioCustomerClaimConfiguration : IEntityTypeConfiguration<MaxioCustomerClaim>
{
    public void Configure(EntityTypeBuilder<MaxioCustomerClaim> builder)
    {
        builder.HasKey(c => c.UserName);
        builder.Property(c => c.UserName).HasMaxLength(256);
    }
}

public class PlanClaimConfiguration : IEntityTypeConfiguration<PlanClaim>
{
    public void Configure(EntityTypeBuilder<PlanClaim> builder)
    {
        builder.HasKey(c => new { c.CatalogBrandId, c.NormalizedName });
        builder.Property(c => c.NormalizedName).HasMaxLength(256);
        builder.Property(c => c.Handle).HasMaxLength(256).IsRequired();
    }
}

public class CurrencyPriceClaimConfiguration : IEntityTypeConfiguration<CurrencyPriceClaim>
{
    public void Configure(EntityTypeBuilder<CurrencyPriceClaim> builder)
    {
        builder.HasKey(c => new { c.PlanId, c.Currency });
        builder.Property(c => c.Currency).HasMaxLength(10);
    }
}
