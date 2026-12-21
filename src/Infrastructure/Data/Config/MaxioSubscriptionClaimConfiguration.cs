using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionBilling;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioSubscriptionClaimConfiguration : IEntityTypeConfiguration<MaxioSubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<MaxioSubscriptionClaim> builder)
    {
        builder.ToTable("MaxioSubscriptionClaims");

        // The deterministic Maxio subscription reference (user-scoped + plan-scoped) IS the
        // primary key: a second claim for the same (user, plan) is refused by the store itself,
        // before any write reaches Maxio. See plan §5 row 9 and DUPLICATE CLAIMS.
        builder.HasKey(c => c.Reference);

        builder.Property(c => c.Reference)
            .IsRequired()
            .HasMaxLength(200);

        builder.Property(c => c.UserName)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(c => c.ProductHandle)
            .IsRequired()
            .HasMaxLength(128);

        builder.Property(c => c.State)
            .HasMaxLength(64);

        builder.HasIndex(c => c.UserName);
    }
}