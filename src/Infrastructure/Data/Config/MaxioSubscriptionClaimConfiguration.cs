using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionBilling;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioSubscriptionClaimConfiguration : IEntityTypeConfiguration<MaxioSubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<MaxioSubscriptionClaim> builder)
    {
        // Composite primary key (user + plan) — the duplicate-prevention refusal for the
        // subscription-create write; enforced by every provider, including the in-memory one.
        builder.HasKey(c => new { c.ExternalUserId, c.ProductHandle });
        builder.Property(c => c.ExternalUserId).IsRequired().HasMaxLength(256);
        builder.Property(c => c.ProductHandle).IsRequired().HasMaxLength(256);
        builder.Property(c => c.Reference).IsRequired().HasMaxLength(64);
    }
}