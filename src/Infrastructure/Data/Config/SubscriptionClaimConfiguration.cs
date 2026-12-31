using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        builder.HasKey(c => c.ClaimKey);

        // "subscribe:" + an Identity user name (at most 256 characters).
        builder.Property(c => c.ClaimKey)
            .HasMaxLength(300);

        builder.Property(c => c.SubscriptionReference)
            .IsRequired()
            .HasMaxLength(64);

        builder.Property(c => c.Version)
            .IsConcurrencyToken();
    }
}
