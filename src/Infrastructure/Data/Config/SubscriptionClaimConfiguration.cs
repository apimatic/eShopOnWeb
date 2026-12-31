using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        // The primary key is what refuses a duplicate claim.
        builder.HasKey(c => c.Key);

        builder.Property(c => c.Key)
            .HasMaxLength(450);

        builder.Property(c => c.ProviderReference)
            .IsRequired()
            .HasMaxLength(450);

        builder.Property(c => c.Version)
            .IsConcurrencyToken();
    }
}
