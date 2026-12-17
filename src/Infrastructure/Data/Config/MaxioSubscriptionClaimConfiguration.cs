using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioSubscriptionClaimConfiguration : IEntityTypeConfiguration<MaxioSubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<MaxioSubscriptionClaim> builder)
    {
        builder.HasKey(c => c.Reference);
        builder.Property(c => c.Reference).HasMaxLength(256).IsRequired();
        builder.Property(c => c.SubscriptionReference).HasMaxLength(512).IsRequired();
        builder.Property(c => c.ProductHandle).HasMaxLength(256).IsRequired();
        builder.Property(c => c.Status).HasMaxLength(32).IsRequired();
    }
}
