using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioCustomerLinkConfiguration : IEntityTypeConfiguration<MaxioCustomerLink>
{
    public void Configure(EntityTypeBuilder<MaxioCustomerLink> builder)
    {
        builder.HasKey(x => x.BuyerId);
        builder.Property(x => x.BuyerId).HasMaxLength(256);
    }
}

public class BillingPlanConfiguration : IEntityTypeConfiguration<BillingPlan>
{
    public void Configure(EntityTypeBuilder<BillingPlan> builder)
    {
        builder.HasKey(x => x.Handle);
        builder.Property(x => x.Handle).HasMaxLength(100);
        builder.Property(x => x.Name).IsRequired().HasMaxLength(100);
        builder.HasIndex(x => x.ProductId);
    }
}

public class PlanSubscriptionConfiguration : IEntityTypeConfiguration<PlanSubscription>
{
    public void Configure(EntityTypeBuilder<PlanSubscription> builder)
    {
        builder.HasKey(x => x.MaxioSubscriptionId);
        builder.Property(x => x.MaxioSubscriptionId).ValueGeneratedNever();
        builder.Property(x => x.BuyerId).IsRequired().HasMaxLength(256);
        builder.Property(x => x.PlanHandle).IsRequired().HasMaxLength(100);
    }
}

public class PlanSubscriptionClaimConfiguration : IEntityTypeConfiguration<PlanSubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<PlanSubscriptionClaim> builder)
    {
        builder.HasKey(x => new { x.BuyerId, x.PlanHandle });
        builder.Property(x => x.BuyerId).HasMaxLength(256);
        builder.Property(x => x.PlanHandle).HasMaxLength(100);
    }
}
