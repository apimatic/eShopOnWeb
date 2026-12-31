using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        // The primary key is what refuses a duplicate claim, on SQL Server and in memory alike.
        builder.HasKey(c => c.Id);

        builder.Property(c => c.Id)
            .HasMaxLength(BillingClaim.KeyLength)
            .ValueGeneratedNever();

        builder.Property(c => c.Kind)
            .IsRequired()
            .HasMaxLength(BillingClaim.KindMaxLength);

        builder.Property(c => c.Reference)
            .IsRequired()
            .HasMaxLength(BillingClaim.ReferenceMaxLength);

        builder.Property(c => c.Version)
            .IsConcurrencyToken();

        builder.HasIndex(c => new { c.Status, c.ClaimedAt });
    }
}
