using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        builder.ToTable("SubscriptionClaims");
        builder.HasKey(c => c.SubscriptionReference);
        builder.Property(c => c.SubscriptionReference).HasMaxLength(100).ValueGeneratedNever();
        builder.Property(c => c.CustomerReference).IsRequired().HasMaxLength(100);
        builder.Property(c => c.PlanHandle).IsRequired().HasMaxLength(200);
        builder.Property(c => c.Status).IsRequired();
    }
}
