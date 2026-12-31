using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        builder.ToTable("SubscriptionClaims");

        // One claim per shopper: the primary key is what refuses a concurrent second request.
        builder.HasKey(claim => claim.ShopperReference);
        builder.Property(claim => claim.ShopperReference).HasMaxLength(300);

        builder.Property(claim => claim.Token).IsConcurrencyToken();
        builder.Property(claim => claim.PlanHandle).IsRequired().HasMaxLength(255);
        builder.Property(claim => claim.SubscriptionReference).HasMaxLength(600);
    }
}
