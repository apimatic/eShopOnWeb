using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        builder.ToTable("BillingClaims");
        builder.HasKey(c => new { c.Operation, c.Key });
        builder.Property(c => c.Operation).HasMaxLength(40).IsRequired();
        builder.Property(c => c.Key).HasMaxLength(300).IsRequired();
        builder.Property(c => c.State).HasMaxLength(20).IsRequired();
    }
}
