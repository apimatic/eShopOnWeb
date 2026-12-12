using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingCustomerConfiguration : IEntityTypeConfiguration<BillingCustomer>
{
    public void Configure(EntityTypeBuilder<BillingCustomer> builder)
    {
        builder.ToTable("BillingCustomers");

        // The primary key is the duplicate guard: every provider (in-memory included) refuses a second row.
        builder.HasKey(c => c.CustomerReference);

        builder.Property(c => c.CustomerReference)
            .HasMaxLength(64)
            .IsRequired();

        builder.Property(c => c.UserName)
            .HasMaxLength(256)
            .IsRequired();

        builder.Property(c => c.State)
            .HasConversion<string>()
            .HasMaxLength(16)
            .IsRequired();
    }
}
