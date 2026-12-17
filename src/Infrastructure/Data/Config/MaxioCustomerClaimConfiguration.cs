using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Subscriptions;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioCustomerClaimConfiguration : IEntityTypeConfiguration<MaxioCustomerClaim>
{
    public void Configure(EntityTypeBuilder<MaxioCustomerClaim> builder)
    {
        builder.ToTable("MaxioCustomerClaims");
        builder.HasKey(c => c.Reference);
        builder.Property(c => c.Reference).HasMaxLength(128).IsRequired();
        builder.Property(c => c.UserIdentity).HasMaxLength(256).IsRequired();
    }
}
