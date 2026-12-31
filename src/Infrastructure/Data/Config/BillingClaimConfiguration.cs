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

        // 450 characters is the longest nvarchar SQL Server accepts as an index key.
        builder.Property(c => c.Key)
            .HasMaxLength(450);

        builder.Property(c => c.Reference)
            .IsRequired()
            .HasMaxLength(450);

        builder.Property(c => c.Version)
            .IsConcurrencyToken();

        builder.HasIndex(c => new { c.State, c.UpdatedAt });
    }
}
