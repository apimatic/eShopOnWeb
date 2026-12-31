using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        builder.ToTable("BillingClaims");

        // The primary key is what refuses a duplicate claim.
        builder.HasKey(c => c.Key);

        builder.Property(c => c.Key)
            .HasMaxLength(BillingClaim.MaxKeyLength);

        builder.Property(c => c.Token)
            .IsConcurrencyToken();

        builder.Property(c => c.Reference)
            .IsRequired()
            .HasMaxLength(BillingClaim.MaxKeyLength);
    }
}
