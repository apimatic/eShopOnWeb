using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        builder.ToTable("BillingClaims");

        // The primary key is the duplicate guard: unlike a unique index, the in-memory provider enforces it too.
        builder.HasKey(c => c.Reference);

        builder.Property(c => c.Reference)
            .HasMaxLength(100);

        builder.Property(c => c.AttemptToken)
            .IsConcurrencyToken();

        builder.Property(c => c.ProviderId)
            .HasMaxLength(50);
    }
}
