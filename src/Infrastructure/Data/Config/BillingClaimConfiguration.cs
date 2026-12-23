using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        builder.HasKey(c => c.Id);

        // Plan handles are chosen at the provider; 450 is the longest string SQL Server accepts as a key.
        builder.Property(c => c.Id).HasMaxLength(450).ValueGeneratedNever();
        builder.Property(c => c.Reference).IsRequired().HasMaxLength(450);
        builder.Property(c => c.Version).IsConcurrencyToken();
        builder.HasIndex(c => new { c.Status, c.ExpiresAt });
    }
}
