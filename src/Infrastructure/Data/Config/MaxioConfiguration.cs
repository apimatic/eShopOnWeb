using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioClaimConfiguration : IEntityTypeConfiguration<MaxioClaim>
{
    public void Configure(EntityTypeBuilder<MaxioClaim> builder)
    {
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key).HasMaxLength(300);
        builder.Property(c => c.State).IsRequired().HasMaxLength(20);
    }
}

public class MaxioCustomerLinkConfiguration : IEntityTypeConfiguration<MaxioCustomerLink>
{
    public void Configure(EntityTypeBuilder<MaxioCustomerLink> builder)
    {
        builder.HasKey(c => c.UserName);
        builder.Property(c => c.UserName).HasMaxLength(256);
        builder.Property(c => c.Reference).IsRequired().HasMaxLength(100);
    }
}

public class BrandProductFamilyConfiguration : IEntityTypeConfiguration<BrandProductFamily>
{
    public void Configure(EntityTypeBuilder<BrandProductFamily> builder)
    {
        builder.HasKey(c => c.CatalogBrandId);
        builder.Property(c => c.CatalogBrandId).ValueGeneratedNever();
    }
}
