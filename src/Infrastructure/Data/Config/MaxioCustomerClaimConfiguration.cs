using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Maxio;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioCustomerClaimConfiguration : IEntityTypeConfiguration<MaxioCustomerClaim>
{
    public void Configure(EntityTypeBuilder<MaxioCustomerClaim> builder)
    {
        builder.HasKey(claim => claim.Reference);
        builder.Property(claim => claim.Reference).HasMaxLength(128).IsRequired();
        builder.Property(claim => claim.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
    }
}
