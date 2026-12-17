using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Subscriptions;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioSubscriptionRecordConfiguration : IEntityTypeConfiguration<MaxioSubscriptionRecord>
{
    public void Configure(EntityTypeBuilder<MaxioSubscriptionRecord> builder)
    {
        builder.HasKey(s => s.ClaimKey);
        builder.Property(s => s.ClaimKey).HasMaxLength(512).IsRequired();
        builder.Property(s => s.UserReference).HasMaxLength(256).IsRequired();
        builder.Property(s => s.PlanHandle).HasMaxLength(256).IsRequired();
        builder.Property(s => s.SubscriptionReference).HasMaxLength(128).IsRequired();
        builder.Property(s => s.Status).HasMaxLength(32).IsRequired();
    }
}
