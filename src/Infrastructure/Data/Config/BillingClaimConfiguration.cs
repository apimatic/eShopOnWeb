using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        // The key is what refuses a duplicate. It must stay the key: the in-memory provider does not enforce unique indexes.
        builder.HasKey(c => c.Reference);

        builder.Property(c => c.Reference)
            .HasMaxLength(100);

        builder.Property(c => c.Version)
            .IsConcurrencyToken();

        builder.HasIndex(c => new { c.Status, c.LeaseExpiresAt });
    }
}
