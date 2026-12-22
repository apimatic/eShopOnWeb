using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionBilling;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioCustomerClaimConfiguration : IEntityTypeConfiguration<MaxioCustomerClaim>
{
    public void Configure(EntityTypeBuilder<MaxioCustomerClaim> builder)
    {
        // The primary key is the duplicate-prevention refusal: the store rejects the second
        // concurrent claim (primary keys are enforced by every provider, including the
        // in-memory one, unlike unique indexes).
        builder.HasKey(c => c.ExternalUserId);
        builder.Property(c => c.ExternalUserId).IsRequired().HasMaxLength(256);
    }
}