using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingPlanConfiguration : IEntityTypeConfiguration<BillingPlan>
{
    public void Configure(EntityTypeBuilder<BillingPlan> builder)
    {
        builder.ToTable("BillingPlans");
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Handle).IsRequired().HasMaxLength(100);
        builder.HasIndex(p => p.Handle).IsUnique();
        builder.Property(p => p.Name).IsRequired().HasMaxLength(200);
        builder.HasOne<Microsoft.eShopWeb.ApplicationCore.Entities.CatalogBrand>()
            .WithMany().HasForeignKey(p => p.CatalogBrandId);
    }
}

public class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        builder.ToTable("BillingClaims");
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key).HasMaxLength(300);
        builder.Property(c => c.Result).HasMaxLength(500);
    }
}
