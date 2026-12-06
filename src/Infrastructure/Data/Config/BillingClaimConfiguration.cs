using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        builder.ToTable("BillingClaim");
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key).HasMaxLength(256).IsRequired();
        builder.Property(c => c.ExternalRef).HasMaxLength(256);
    }
}
