using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        builder.ToTable("BillingClaims");
        builder.HasKey(c => c.Key);

        builder.Property(c => c.Key)
            .HasMaxLength(450);
        builder.Property(c => c.ProviderReference)
            .HasMaxLength(512);
        builder.Property(c => c.Version)
            .IsConcurrencyToken();
    }
}
