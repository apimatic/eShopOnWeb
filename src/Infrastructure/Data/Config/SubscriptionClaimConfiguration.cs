using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        // The primary key is what refuses a second claim for the same write.
        builder.HasKey(c => c.Key);

        builder.Property(c => c.Key)
            .HasMaxLength(SubscriptionClaim.KeyMaxLength);

        builder.Property(c => c.ProviderReference)
            .IsRequired()
            .HasMaxLength(SubscriptionClaim.KeyMaxLength);

        builder.Property(c => c.Version)
            .IsConcurrencyToken();
    }
}
