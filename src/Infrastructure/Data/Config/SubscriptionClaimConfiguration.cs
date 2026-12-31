using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        builder.ToTable("SubscriptionClaims");

        // The primary key is what rejects a second concurrent claim for the same shopper.
        builder.HasKey(c => c.UserReference);

        builder.Property(c => c.UserReference)
            .HasMaxLength(256);

        builder.Property(c => c.Version)
            .IsConcurrencyToken();

        builder.Property(c => c.PendingSubscriptionReference)
            .HasMaxLength(512);
    }
}
