using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioSubscriptionClaimConfiguration : IEntityTypeConfiguration<MaxioSubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<MaxioSubscriptionClaim> builder)
    {
        builder.ToTable("MaxioSubscriptionClaims");
        builder.HasKey(c => new { c.UserId, c.PlanHandle });
        builder.Property(c => c.UserId).HasMaxLength(450).IsRequired();
        builder.Property(c => c.PlanHandle).HasMaxLength(255).IsRequired();
        builder.Property(c => c.SubscriptionReference).HasMaxLength(255).IsRequired();
        builder.Property(c => c.State).HasMaxLength(32).IsRequired();
        builder.Property(c => c.PlanName).HasMaxLength(255);
        builder.Property(c => c.SubscriptionState).HasMaxLength(64);
    }
}
