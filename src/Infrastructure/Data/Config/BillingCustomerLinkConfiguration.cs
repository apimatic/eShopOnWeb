using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingCustomerLinkConfiguration : IEntityTypeConfiguration<BillingCustomerLink>
{
    public void Configure(EntityTypeBuilder<BillingCustomerLink> builder)
    {
        builder.HasKey(l => l.UserReference);

        builder.Property(l => l.UserReference).IsRequired().HasMaxLength(256);
        builder.Property(l => l.ConcurrencyStamp).IsRequired().HasMaxLength(64).IsConcurrencyToken();
        builder.Ignore(l => l.IsComplete);
    }
}
