using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        // The composite primary key is the duplicate-prevention refusal: the store rejects the
        // second claim for the same (user, plan) — primary keys are refused even by the
        // in-memory provider (a unique index may not be).
        builder.HasKey(claim => new { claim.UserKey, claim.ProductHandle });

        builder.Property(claim => claim.UserKey)
            .IsRequired()
            .HasMaxLength(64);

        builder.Property(claim => claim.ProductHandle)
            .IsRequired()
            .HasMaxLength(128);

        builder.Property(claim => claim.Status);

        builder.Property(claim => claim.SubscriptionId);

        builder.Property(claim => claim.CreatedAtUtc);
    }
}