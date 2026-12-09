using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioCustomerLinkConfiguration : IEntityTypeConfiguration<MaxioCustomerLink>
{
    public void Configure(EntityTypeBuilder<MaxioCustomerLink> builder)
    {
        builder.HasKey(x => x.BuyerId);
        builder.Property(x => x.BuyerId).HasMaxLength(256);
    }
}

public class MaxioSubscriptionLinkConfiguration : IEntityTypeConfiguration<MaxioSubscriptionLink>
{
    public void Configure(EntityTypeBuilder<MaxioSubscriptionLink> builder)
    {
        builder.HasKey(x => new { x.BuyerId, x.PlanHandle });
        builder.Property(x => x.BuyerId).HasMaxLength(256);
        builder.Property(x => x.PlanHandle).HasMaxLength(200);
        builder.Property(x => x.ClaimReference).HasMaxLength(64).IsRequired();
        builder.HasIndex(x => x.MaxioSubscriptionId);
    }
}

public class MaxioBrandFamilyConfiguration : IEntityTypeConfiguration<MaxioBrandFamily>
{
    public void Configure(EntityTypeBuilder<MaxioBrandFamily> builder)
    {
        builder.HasKey(x => x.CatalogBrandId);
        builder.Property(x => x.CatalogBrandId).ValueGeneratedNever();
    }
}

public class MaxioPlanClaimConfiguration : IEntityTypeConfiguration<MaxioPlanClaim>
{
    public void Configure(EntityTypeBuilder<MaxioPlanClaim> builder)
    {
        builder.HasKey(x => x.Handle);
        builder.Property(x => x.Handle).HasMaxLength(200);
    }
}

public class MaxioCurrencyPriceClaimConfiguration : IEntityTypeConfiguration<MaxioCurrencyPriceClaim>
{
    public void Configure(EntityTypeBuilder<MaxioCurrencyPriceClaim> builder)
    {
        builder.HasKey(x => new { x.ProductId, x.Currency });
        builder.Property(x => x.ProductId).ValueGeneratedNever();
        builder.Property(x => x.Currency).HasMaxLength(3);
    }
}
