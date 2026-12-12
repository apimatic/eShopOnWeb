using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingCustomerLinkConfiguration : IEntityTypeConfiguration<BillingCustomerLink>
{
    public void Configure(EntityTypeBuilder<BillingCustomerLink> builder)
    {
        // The primary key IS the duplicate-prevention claim: every provider (in-memory included) refuses a second insert.
        builder.HasKey(l => l.UserName);

        builder.Property(l => l.UserName)
            .HasMaxLength(256);

        builder.Property(l => l.CustomerReference)
            .IsRequired()
            .HasMaxLength(64);

        builder.Property(l => l.State)
            .HasConversion<string>()
            .HasMaxLength(16);

        builder.Property(l => l.Version)
            .IsConcurrencyToken();
    }
}
