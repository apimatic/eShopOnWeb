using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        builder.HasKey(c => new { c.CustomerReference, c.PlanHandle });
        builder.Property(c => c.CustomerReference).HasMaxLength(256);
        builder.Property(c => c.PlanHandle).HasMaxLength(256);
    }
}
