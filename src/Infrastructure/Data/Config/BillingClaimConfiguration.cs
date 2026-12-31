using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        builder.ToTable("BillingClaims");

        // The primary key is what refuses a second claim, on every provider including in-memory.
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key)
            .HasMaxLength(450);

        builder.Property(c => c.Reference)
            .IsRequired()
            .HasMaxLength(64)
            .IsConcurrencyToken();
    }
}
