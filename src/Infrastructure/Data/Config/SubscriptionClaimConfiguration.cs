using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        // The primary key is what refuses a second claim for the same shopper.
        builder.HasKey(claim => claim.Id);
        builder.Property(claim => claim.Id).HasMaxLength(64).ValueGeneratedNever();
        builder.Property(claim => claim.AttemptId).IsConcurrencyToken();
        builder.Property(claim => claim.SubscriptionReference).HasMaxLength(100);
    }
}
