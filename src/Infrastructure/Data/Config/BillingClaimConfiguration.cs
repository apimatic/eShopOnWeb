using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        builder.HasKey(c => new { c.UserName, c.PlanHandle });
        builder.Property(c => c.UserName).HasMaxLength(256);
        builder.Property(c => c.PlanHandle).HasMaxLength(200);
        builder.Property(c => c.Reference).IsRequired().HasMaxLength(100);
    }
}

public class PlanClaimConfiguration : IEntityTypeConfiguration<PlanClaim>
{
    public void Configure(EntityTypeBuilder<PlanClaim> builder)
    {
        builder.HasKey(c => new { c.BrandId, c.NormalizedName });
        builder.Property(c => c.NormalizedName).HasMaxLength(200);
    }
}
