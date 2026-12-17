using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioSubscriptionClaimConfiguration : IEntityTypeConfiguration<MaxioSubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<MaxioSubscriptionClaim> builder)
    {
        builder.ToTable("MaxioSubscriptionClaims");
        builder.HasKey(x => new { x.UserId, x.PlanHandle });

        builder.Property(x => x.UserId).IsRequired().HasMaxLength(256);
        builder.Property(x => x.PlanHandle).IsRequired().HasMaxLength(256);
        builder.Property(x => x.Reference).IsRequired().HasMaxLength(512);
        builder.Property(x => x.Status).IsRequired();
    }
}
