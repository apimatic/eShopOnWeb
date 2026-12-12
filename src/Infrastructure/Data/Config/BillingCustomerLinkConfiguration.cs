using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingCustomerLinkConfiguration : IEntityTypeConfiguration<BillingCustomerLink>
{
    public void Configure(EntityTypeBuilder<BillingCustomerLink> builder)
    {
        // The primary key IS the duplicate-prevention claim: every provider (in-memory included) refuses a second insert.
        builder.HasKey(l => l.CustomerReference);
        builder.Property(l => l.CustomerReference).HasMaxLength(64).ValueGeneratedNever();
        builder.Property(l => l.UserName).IsRequired().HasMaxLength(256);
        builder.Property(l => l.Status).HasConversion<string>().HasMaxLength(16);
    }
}
