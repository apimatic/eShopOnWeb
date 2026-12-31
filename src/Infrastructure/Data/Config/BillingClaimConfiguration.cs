using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        builder.ToTable("BillingClaims");

        // The primary key is what refuses a duplicate claim, so it is never generated.
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id)
            .HasMaxLength(450)
            .ValueGeneratedNever();

        builder.Property(c => c.HolderId)
            .IsConcurrencyToken();

        builder.Property(c => c.ProviderId)
            .HasMaxLength(64);
    }
}
