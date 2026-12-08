using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioCustomerLinkConfiguration : IEntityTypeConfiguration<MaxioCustomerLink>
{
    public void Configure(EntityTypeBuilder<MaxioCustomerLink> builder)
    {
        builder.HasKey(l => l.BuyerId);
        builder.Property(l => l.BuyerId).HasMaxLength(256);
    }
}

public class MaxioSubscriptionLinkConfiguration : IEntityTypeConfiguration<MaxioSubscriptionLink>
{
    public void Configure(EntityTypeBuilder<MaxioSubscriptionLink> builder)
    {
        builder.HasKey(l => new { l.BuyerId, l.PlanHandle });
        builder.Property(l => l.BuyerId).HasMaxLength(256);
        builder.Property(l => l.PlanHandle).HasMaxLength(200);
        builder.Property(l => l.Reference).IsRequired().HasMaxLength(100);
        builder.HasIndex(l => l.MaxioSubscriptionId);
    }
}

public class PlanBrandLinkConfiguration : IEntityTypeConfiguration<PlanBrandLink>
{
    public void Configure(EntityTypeBuilder<PlanBrandLink> builder)
    {
        builder.HasKey(l => l.Handle);
        builder.Property(l => l.Handle).HasMaxLength(200);
    }
}

public class PlanCurrencyPriceLinkConfiguration : IEntityTypeConfiguration<PlanCurrencyPriceLink>
{
    public void Configure(EntityTypeBuilder<PlanCurrencyPriceLink> builder)
    {
        builder.HasKey(l => new { l.MaxioProductId, l.Currency });
        builder.Property(l => l.Currency).HasMaxLength(10);
    }
}
