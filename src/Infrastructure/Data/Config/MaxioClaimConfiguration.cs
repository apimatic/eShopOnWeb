using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioClaimConfiguration : IEntityTypeConfiguration<MaxioClaim>
{
    public void Configure(EntityTypeBuilder<MaxioClaim> builder)
    {
        builder.HasKey(c => c.ClaimKey);
        builder.Property(c => c.ClaimKey).HasMaxLength(256);
        builder.Property(c => c.State).HasMaxLength(16).IsRequired();
        builder.Property(c => c.ResultRef).HasMaxLength(2048);
    }
}

public class MaxioSubscriptionOwnerConfiguration : IEntityTypeConfiguration<MaxioSubscriptionOwner>
{
    public void Configure(EntityTypeBuilder<MaxioSubscriptionOwner> builder)
    {
        builder.HasKey(o => o.SubscriptionId);
        builder.Property(o => o.SubscriptionId).ValueGeneratedNever();
        builder.Property(o => o.OwnerUserId).HasMaxLength(450).IsRequired();
        builder.Property(o => o.PlanHandle).HasMaxLength(256).IsRequired();
    }
}
