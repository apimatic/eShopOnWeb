using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingCustomerLinkConfiguration : IEntityTypeConfiguration<BillingCustomerLink>
{
    public void Configure(EntityTypeBuilder<BillingCustomerLink> builder)
    {
        // The primary key is the duplicate-claim guard: the store refuses a second claim for the same user.
        builder.HasKey(l => l.UserReference);

        builder.Property(l => l.UserReference)
            .HasMaxLength(256)
            .ValueGeneratedNever();

        builder.Property(l => l.Status)
            .HasConversion<string>()
            .HasMaxLength(32);

        // Optimistic concurrency: taking over or releasing a stale claim fails for all but one caller.
        builder.Property(l => l.UpdatedAt)
            .IsConcurrencyToken();
    }
}
