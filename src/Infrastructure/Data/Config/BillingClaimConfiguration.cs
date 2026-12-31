using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        // The primary key is what refuses a duplicate write, on every provider including in-memory.
        builder.HasKey(c => c.Key);

        builder.Property(c => c.Key)
            .HasMaxLength(BillingClaim.KeyMaxLength);

        // A release or completion only applies to the attempt it was read from.
        builder.Property(c => c.AttemptReference)
            .IsRequired()
            .HasMaxLength(64)
            .IsConcurrencyToken();
    }
}
