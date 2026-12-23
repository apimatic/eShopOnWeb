using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        builder.ToTable("BillingClaims");

        builder.HasKey(claim => claim.Key);

        builder.Property(claim => claim.Key)
            .HasMaxLength(BillingClaim.KeyMaxLength);

        builder.Property(claim => claim.Token)
            .IsRequired()
            .HasMaxLength(BillingClaim.TokenMaxLength)
            .IsConcurrencyToken();

        builder.Property(claim => claim.Status)
            .IsRequired();

        builder.Property(claim => claim.CreatedAt)
            .IsRequired();
    }
}
