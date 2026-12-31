using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        // The primary key is what refuses a second concurrent claim.
        builder.HasKey(c => c.CustomerReference);

        builder.Property(c => c.CustomerReference)
            .IsRequired()
            .HasMaxLength(256);

        // Stops two callers from both taking over the same expired claim.
        builder.Property(c => c.Token)
            .IsConcurrencyToken();
    }
}
