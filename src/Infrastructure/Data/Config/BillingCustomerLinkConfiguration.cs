using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingCustomerLinkConfiguration : IEntityTypeConfiguration<BillingCustomerLink>
{
    public void Configure(EntityTypeBuilder<BillingCustomerLink> builder)
    {
        // The primary key IS the duplicate guard: a second insert for the same shopper is refused
        // by every provider, including the in-memory one (a unique index would not be).
        builder.HasKey(l => l.CustomerReference);

        builder.Property(l => l.CustomerReference)
            .HasMaxLength(256);

        builder.Property(l => l.Status)
            .HasConversion<string>()
            .HasMaxLength(32);

        builder.Property(l => l.Version)
            .IsConcurrencyToken();
    }
}
