using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        // The primary key IS the duplicate-prevention claim: every provider (in-memory included) refuses a second insert.
        builder.HasKey(c => c.ClaimKey);
        builder.Property(c => c.ClaimKey).HasMaxLength(200).ValueGeneratedNever();
        builder.Property(c => c.CustomerReference).IsRequired().HasMaxLength(64);
        builder.Property(c => c.PlanHandle).IsRequired().HasMaxLength(128);
        builder.Property(c => c.Status).HasConversion<string>().HasMaxLength(16);
        builder.Property(c => c.State).HasMaxLength(32);
        builder.HasIndex(c => c.CustomerReference);
    }
}
