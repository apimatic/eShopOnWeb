using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Subscriptions;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioSubscriptionClaimConfiguration : IEntityTypeConfiguration<MaxioSubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<MaxioSubscriptionClaim> builder)
    {
        builder.ToTable("MaxioSubscriptionClaims");
        builder.HasKey(c => c.Reference);
        builder.Property(c => c.Reference).HasMaxLength(128).IsRequired();
        builder.Property(c => c.CustomerReference).HasMaxLength(128).IsRequired();
        builder.Property(c => c.UserIdentity).HasMaxLength(256).IsRequired();
        builder.Property(c => c.ProductHandle).HasMaxLength(256).IsRequired();
        builder.Property(c => c.LastKnownState).HasMaxLength(64);
    }
}
