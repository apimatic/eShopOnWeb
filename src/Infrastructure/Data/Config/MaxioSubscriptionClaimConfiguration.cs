using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioSubscriptionClaimConfiguration : IEntityTypeConfiguration<MaxioSubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<MaxioSubscriptionClaim> builder)
    {
        builder.ToTable("MaxioSubscriptionClaims");
        builder.HasKey(x => new { x.UserIdentity, x.PlanHandle });
        builder.Property(x => x.UserIdentity).HasMaxLength(256).IsRequired();
        builder.Property(x => x.PlanHandle).HasMaxLength(256).IsRequired();
        builder.Property(x => x.Reference).HasMaxLength(512).IsRequired();
        builder.Property(x => x.State).HasMaxLength(32).IsRequired();
        builder.HasIndex(x => x.Reference).IsUnique();
    }
}
