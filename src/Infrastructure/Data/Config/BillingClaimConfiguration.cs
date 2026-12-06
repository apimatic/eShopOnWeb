using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        builder.ToTable("BillingClaim");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).HasMaxLength(450).ValueGeneratedNever().IsRequired();
        builder.Property(c => c.ClaimedAt).IsRequired();
    }
}
