using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        // The primary key, not a unique index, is what refuses a duplicate: the in-memory provider enforces only that.
        builder.HasKey(c => c.Key);

        builder.Property(c => c.Key)
            .HasMaxLength(450);

        builder.Property(c => c.ProviderReference)
            .HasMaxLength(450);

        builder.Property(c => c.ProviderId)
            .HasMaxLength(50);

        builder.Property(c => c.Version)
            .IsConcurrencyToken();
    }
}
