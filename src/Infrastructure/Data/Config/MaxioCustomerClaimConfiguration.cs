using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioCustomerClaimConfiguration : IEntityTypeConfiguration<MaxioCustomerClaim>
{
    public void Configure(EntityTypeBuilder<MaxioCustomerClaim> builder)
    {
        builder.ToTable("MaxioCustomerClaims");
        builder.HasKey(x => x.UserId);

        builder.Property(x => x.UserId).IsRequired().HasMaxLength(256);
        builder.Property(x => x.Reference).IsRequired().HasMaxLength(256);
        builder.Property(x => x.Status).IsRequired();
    }
}
