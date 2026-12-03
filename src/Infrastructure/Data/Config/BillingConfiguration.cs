using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        builder.HasKey(c => c.ClaimKey);
        builder.Property(c => c.ClaimKey).HasMaxLength(300);
        builder.Property(c => c.Status).IsRequired().HasMaxLength(20);
    }
}

public class MaxioCustomerLinkConfiguration : IEntityTypeConfiguration<MaxioCustomerLink>
{
    public void Configure(EntityTypeBuilder<MaxioCustomerLink> builder)
    {
        builder.HasKey(c => c.UserName);
        builder.Property(c => c.UserName).HasMaxLength(256);
    }
}

public class PlanBrandConfiguration : IEntityTypeConfiguration<PlanBrand>
{
    public void Configure(EntityTypeBuilder<PlanBrand> builder)
    {
        builder.HasKey(p => p.MaxioProductId);
        builder.Property(p => p.MaxioProductId).ValueGeneratedNever();
        builder.Property(p => p.Handle).IsRequired().HasMaxLength(200);
    }
}
