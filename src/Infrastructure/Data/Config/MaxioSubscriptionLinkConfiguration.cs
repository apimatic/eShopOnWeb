using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioSubscriptionLinkConfiguration : IEntityTypeConfiguration<MaxioSubscriptionLink>
{
    public void Configure(EntityTypeBuilder<MaxioSubscriptionLink> builder)
    {
        builder.ToTable("MaxioSubscriptionLinks");
        builder.HasKey(l => l.UserId);
        builder.Property(l => l.UserId).HasMaxLength(256).ValueGeneratedNever();
        builder.Property(l => l.PlanHandle).IsRequired().HasMaxLength(256);
        builder.Property(l => l.SubscriptionReference).IsRequired().HasMaxLength(512);
        builder.Property(l => l.SnapshotState).HasMaxLength(64);
        builder.Property(l => l.SnapshotPlanName).HasMaxLength(256);
    }
}
