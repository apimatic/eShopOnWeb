using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public sealed class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        // The natural key is the deduplication guard; the surrogate Id is not used.
        builder.Ignore(x => x.Id);
        builder.HasKey(x => x.Key);
        builder.Property(x => x.Key).IsRequired().HasMaxLength(512);
        builder.Property(x => x.Reference).IsRequired().HasMaxLength(512);
        builder.Property(x => x.PlanHandle).HasMaxLength(256);
        builder.Property(x => x.State).HasMaxLength(64);
        builder.Property(x => x.MaxioCustomerId);
        builder.Property(x => x.SubscriptionId);
        builder.Property(x => x.PriceInCents);
        builder.Property(x => x.NextBillingAt);
        builder.Property(x => x.CreatedAt).IsRequired();
        builder.Property(x => x.UpdatedAt);
    }
}
