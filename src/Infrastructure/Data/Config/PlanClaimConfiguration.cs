using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PlanClaimConfiguration : IEntityTypeConfiguration<PlanClaim>
{
    public void Configure(EntityTypeBuilder<PlanClaim> builder)
    {
        builder.ToTable("PlanClaims");
        builder.HasKey(p => p.Handle);
        builder.Property(p => p.Handle).HasMaxLength(200);
    }
}

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        builder.ToTable("SubscriptionClaims");
        builder.HasKey(s => new { s.Shopper, s.PlanHandle });
        builder.Property(s => s.Shopper).HasMaxLength(256);
        builder.Property(s => s.PlanHandle).HasMaxLength(200);
        builder.Property(s => s.SubscriptionReference).HasMaxLength(100);
    }
}
