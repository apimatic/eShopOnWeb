using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioCustomerClaimConfiguration : IEntityTypeConfiguration<MaxioCustomerClaim>
{
    public void Configure(EntityTypeBuilder<MaxioCustomerClaim> builder)
    {
        builder.HasKey(c => c.UserId);
        builder.Property(c => c.UserId).HasMaxLength(256).IsRequired();
        builder.Property(c => c.State).HasMaxLength(32).IsRequired();
        builder.ToTable("MaxioCustomerClaims");
    }
}
