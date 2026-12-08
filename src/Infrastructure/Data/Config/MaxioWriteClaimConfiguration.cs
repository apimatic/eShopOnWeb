using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioWriteClaimConfiguration : IEntityTypeConfiguration<MaxioWriteClaim>
{
    public void Configure(EntityTypeBuilder<MaxioWriteClaim> builder)
    {
        builder.HasKey(c => c.ClaimKey);
        builder.Property(c => c.ClaimKey).HasMaxLength(200).ValueGeneratedNever();
        builder.Property(c => c.State).IsRequired().HasMaxLength(20);
    }
}

public class PlanBrandConfiguration : IEntityTypeConfiguration<PlanBrand>
{
    public void Configure(EntityTypeBuilder<PlanBrand> builder)
    {
        builder.HasKey(p => p.MaxioProductId);
        builder.Property(p => p.MaxioProductId).ValueGeneratedNever();
        builder.HasOne<CatalogBrand>().WithMany().HasForeignKey(p => p.CatalogBrandId).OnDelete(DeleteBehavior.Restrict);
    }
}
