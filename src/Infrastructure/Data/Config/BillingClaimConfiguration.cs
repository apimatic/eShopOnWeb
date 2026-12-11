using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        // The primary key IS the duplicate guard: a second insert of the same claim key is refused by the store.
        builder.HasKey(c => c.Id);

        builder.Property(c => c.Id)
            .IsRequired()
            .HasMaxLength(400)
            .ValueGeneratedNever();

        builder.Property(c => c.UserKey)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(c => c.Kind)
            .IsRequired()
            .HasMaxLength(32);

        builder.Property(c => c.Reference)
            .IsRequired()
            .HasMaxLength(400);

        builder.Property(c => c.State)
            .IsRequired()
            .HasConversion<string>()
            .HasMaxLength(16);

        builder.Property(c => c.Version)
            .IsConcurrencyToken();

        builder.HasIndex(c => new { c.UserKey, c.State });
    }
}
