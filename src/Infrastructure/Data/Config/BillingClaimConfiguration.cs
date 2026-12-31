using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        // The key itself refuses duplicates. A unique index would not do: the in-memory provider ignores those.
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id)
            .HasMaxLength(128)
            .ValueGeneratedNever();

        builder.Property(c => c.Scope)
            .IsRequired()
            .HasMaxLength(32);

        builder.Property(c => c.Reference)
            .IsRequired()
            .HasMaxLength(64);

        builder.Property(c => c.CustomerReference)
            .IsRequired()
            .HasMaxLength(64);

        builder.Property(c => c.Version)
            .IsConcurrencyToken();

        builder.HasIndex(c => new { c.Scope, c.State, c.ExpiresAt });
    }
}
