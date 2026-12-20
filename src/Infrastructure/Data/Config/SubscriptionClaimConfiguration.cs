using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        builder.ToTable("SubscriptionClaims");

        // The key is the duplicate guard: the store rejects a second claim before
        // any Maxio write is attempted.
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key).HasMaxLength(450).IsRequired();
        builder.Property(c => c.UserKey).HasMaxLength(450).IsRequired();
        builder.Property(c => c.PlanHandle).HasMaxLength(200);
        builder.Property(c => c.Status).HasMaxLength(32).IsRequired();
    }
}
