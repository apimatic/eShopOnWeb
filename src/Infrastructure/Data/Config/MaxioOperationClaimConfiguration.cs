using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioOperationClaimConfiguration : IEntityTypeConfiguration<MaxioOperationClaim>
{
    public void Configure(EntityTypeBuilder<MaxioOperationClaim> builder)
    {
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key).HasMaxLength(300);
        builder.Property(c => c.Status).IsRequired().HasMaxLength(20);
    }
}

public class PlanBrandConfiguration : IEntityTypeConfiguration<PlanBrand>
{
    public void Configure(EntityTypeBuilder<PlanBrand> builder)
    {
        builder.HasKey(p => p.ProductId);
        builder.Property(p => p.ProductId).ValueGeneratedNever();
    }
}
