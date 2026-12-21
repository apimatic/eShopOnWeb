using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        builder.ToTable("SubscriptionClaims");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).HasMaxLength(200).IsRequired();
        builder.Property(c => c.UserKey).HasMaxLength(400).IsRequired();
        builder.Property(c => c.PlanHandle).HasMaxLength(200).IsRequired();
        builder.Property(c => c.CustomerReference).HasMaxLength(400).IsRequired();
        builder.Property(c => c.SubscriptionReference).HasMaxLength(400).IsRequired();
        builder.Property(c => c.PlanName).HasMaxLength(200);
        builder.Property(c => c.IntervalUnit).HasMaxLength(20);
        builder.Property(c => c.State).HasMaxLength(40);
        builder.Property(c => c.Status).HasMaxLength(20).IsRequired();
        builder.Property(c => c.FailureReason).HasMaxLength(500);
        builder.HasIndex(c => c.UserKey);
    }
}
