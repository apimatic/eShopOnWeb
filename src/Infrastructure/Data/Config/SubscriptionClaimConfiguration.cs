using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        builder.ToTable("SubscriptionClaims");
        builder.HasKey(c => c.UserId);
        builder.Property(c => c.UserId).HasMaxLength(256).ValueGeneratedNever();
        builder.Property(c => c.Status).HasMaxLength(32).IsRequired();
        builder.Property(c => c.PlanHandle).HasMaxLength(256).IsRequired();
    }
}
