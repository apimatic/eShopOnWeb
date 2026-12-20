using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        // The primary key is the refusal mechanism: a second claim with the same key
        // cannot be saved, even by the in-memory provider used on this machine.
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key).IsRequired().HasMaxLength(512);
        builder.Property(c => c.Status).IsRequired().HasMaxLength(32);
        builder.Property(c => c.ResultJson).HasColumnType("nvarchar(max)");
    }
}
