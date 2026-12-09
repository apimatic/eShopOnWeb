using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PlanConfiguration : IEntityTypeConfiguration<Plan>
{
    public void Configure(EntityTypeBuilder<Plan> builder)
    {
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Id).ValueGeneratedOnAdd();
        builder.Property(p => p.Name).IsRequired().HasMaxLength(100);
        builder.Property(p => p.Handle).IsRequired().HasMaxLength(100);
        builder.HasIndex(p => p.Handle).IsUnique();
        builder.Property(p => p.Currency).IsRequired().HasMaxLength(10);
        builder.HasOne<CatalogBrand>().WithMany().HasForeignKey(p => p.CatalogBrandId).OnDelete(DeleteBehavior.Restrict);
    }
}
