using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        // The primary key IS the duplicate-prevention claim for enrollment:
        // "{userId}:{productHandle}" — the store refuses a second insert for the same
        // user+plan before any provider call is made.
        builder.HasKey(c => c.ClaimKey);
        builder.Property(c => c.ClaimKey).IsRequired().HasMaxLength(400);
        builder.Property(c => c.UserId).IsRequired().HasMaxLength(256);
        builder.Property(c => c.ProductHandle).IsRequired().HasMaxLength(128);
        builder.Property(c => c.Reference).IsRequired().HasMaxLength(128);
        builder.Property(c => c.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
        builder.Property(c => c.State).HasMaxLength(64);
        builder.Property(c => c.ClaimedAt).IsRequired();
        builder.HasIndex(c => c.UserId);
    }
}