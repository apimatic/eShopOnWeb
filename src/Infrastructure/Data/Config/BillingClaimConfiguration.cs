using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        // The primary key is the duplicate guard: unlike a unique index, the in-memory provider enforces it too.
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id)
            .HasMaxLength(100)
            .IsUnicode(false)
            .ValueGeneratedNever();

        builder.Property(c => c.Reference)
            .IsRequired()
            .HasMaxLength(1024);

        builder.Property(c => c.CustomerReference)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(c => c.Version)
            .IsConcurrencyToken();

        builder.HasIndex(c => c.CustomerReference);
    }
}
