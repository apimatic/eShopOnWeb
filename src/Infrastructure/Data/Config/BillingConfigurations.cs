using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingPlanConfiguration : IEntityTypeConfiguration<BillingPlan>
{
    public void Configure(EntityTypeBuilder<BillingPlan> builder)
    {
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Id).ValueGeneratedOnAdd();
        builder.Property(p => p.Handle).IsRequired().HasMaxLength(100);
        builder.HasIndex(p => p.Handle).IsUnique();
        builder.Property(p => p.Name).IsRequired().HasMaxLength(100);
        builder.Property(p => p.MonthlyPrice).HasColumnType("decimal(18,2)");
    }
}

public class BillingPlanClaimConfiguration : IEntityTypeConfiguration<BillingPlanClaim>
{
    public void Configure(EntityTypeBuilder<BillingPlanClaim> builder)
    {
        builder.HasKey(c => c.Handle);
        builder.Property(c => c.Handle).HasMaxLength(100);
    }
}

public class BillingSubscriptionClaimConfiguration : IEntityTypeConfiguration<BillingSubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<BillingSubscriptionClaim> builder)
    {
        builder.HasKey(c => new { c.UserId, c.PlanHandle });
        builder.Property(c => c.UserId).HasMaxLength(450);
        builder.Property(c => c.PlanHandle).HasMaxLength(100);
        builder.Property(c => c.Reference).HasMaxLength(200);
    }
}

public class BillingCurrencyPriceClaimConfiguration : IEntityTypeConfiguration<BillingCurrencyPriceClaim>
{
    public void Configure(EntityTypeBuilder<BillingCurrencyPriceClaim> builder)
    {
        builder.HasKey(c => new { c.PlanId, c.Currency });
        builder.Property(c => c.Currency).HasMaxLength(3);
    }
}
