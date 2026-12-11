using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        builder.HasKey(c => new { c.Kind, c.Key });
        builder.Property(c => c.Kind).HasMaxLength(40).IsRequired();
        builder.Property(c => c.Key).HasMaxLength(300).IsRequired();
        builder.Property(c => c.Reference).HasMaxLength(100);
    }
}
