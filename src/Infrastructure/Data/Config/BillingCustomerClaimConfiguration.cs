using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingCustomerClaimConfiguration : IEntityTypeConfiguration<BillingCustomerClaim>
{
    public void Configure(EntityTypeBuilder<BillingCustomerClaim> builder)
    {
        // The primary key is what refuses a second concurrent claim.
        builder.HasKey(c => c.CustomerReference);

        builder.Property(c => c.CustomerReference)
            .HasMaxLength(256);

        builder.Property(c => c.Token)
            .IsConcurrencyToken();
    }
}
