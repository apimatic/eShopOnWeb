using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        builder.HasKey(c => c.Id);

        builder.Property(c => c.Id)
            .HasMaxLength(100)
            .ValueGeneratedNever();

        builder.Property(c => c.ProviderReference)
            .HasMaxLength(400);

        builder.Property(c => c.Version)
            .IsConcurrencyToken()
            .ValueGeneratedNever();

        builder.HasIndex(c => new { c.Status, c.LeaseExpiresAt });
    }
}
