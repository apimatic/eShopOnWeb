using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        builder.ToTable("SubscriptionClaims");

        // The primary key is what refuses a second concurrent enrollment.
        builder.HasKey(c => c.CustomerReference);

        builder.Property(c => c.CustomerReference)
            .HasMaxLength(300);

        builder.Property(c => c.PlanHandle)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(c => c.SubscriptionReference)
            .HasMaxLength(64);

        builder.Property(c => c.ClaimToken)
            .IsConcurrencyToken();
    }
}
