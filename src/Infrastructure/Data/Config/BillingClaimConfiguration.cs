using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        builder.HasKey(claim => claim.ClaimKey);
        builder.Property(claim => claim.ClaimKey).HasMaxLength(200).IsRequired();
        builder.Property(claim => claim.Reference).HasMaxLength(200);
        builder.Property(claim => claim.CreatedAt).IsRequired();
    }
}
