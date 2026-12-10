using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioCustomerLinkConfiguration : IEntityTypeConfiguration<MaxioCustomerLink>
{
    public void Configure(EntityTypeBuilder<MaxioCustomerLink> builder)
    {
        builder.HasKey(l => l.UserName);
        builder.Property(l => l.UserName).HasMaxLength(256);
    }
}

public class PlanBrandConfiguration : IEntityTypeConfiguration<PlanBrand>
{
    public void Configure(EntityTypeBuilder<PlanBrand> builder)
    {
        builder.HasKey(p => p.Handle);
        builder.Property(p => p.Handle).HasMaxLength(255);
        builder.HasOne<CatalogBrand>().WithMany().HasForeignKey(p => p.CatalogBrandId);
    }
}

public class PlanCurrencyPriceConfiguration : IEntityTypeConfiguration<PlanCurrencyPrice>
{
    public void Configure(EntityTypeBuilder<PlanCurrencyPrice> builder)
    {
        builder.HasKey(p => new { p.MaxioProductId, p.Currency });
        builder.Property(p => p.Currency).HasMaxLength(8);
    }
}

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        builder.HasKey(c => new { c.UserName, c.PlanHandle });
        builder.Property(c => c.UserName).HasMaxLength(256);
        builder.Property(c => c.PlanHandle).HasMaxLength(255);
    }
}
