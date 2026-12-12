using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingCustomerLinkConfiguration : IEntityTypeConfiguration<BillingCustomerLink>
{
    public void Configure(EntityTypeBuilder<BillingCustomerLink> builder)
    {
        builder.ToTable("BillingCustomerLinks");

        // The claim: one row per shopper, refused by the primary key for a second request.
        builder.HasKey(l => l.CustomerReference);
        builder.Property(l => l.CustomerReference)
            .HasMaxLength(256)
            .ValueGeneratedNever();

        builder.Property(l => l.Status).IsRequired();
        builder.Property(l => l.ConcurrencyStamp).IsConcurrencyToken();
    }
}
