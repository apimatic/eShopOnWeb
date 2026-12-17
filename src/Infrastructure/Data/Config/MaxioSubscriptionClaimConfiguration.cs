using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Maxio;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioSubscriptionClaimConfiguration : IEntityTypeConfiguration<MaxioSubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<MaxioSubscriptionClaim> builder)
    {
        builder.HasKey(claim => claim.Reference);
        builder.Property(claim => claim.Reference).HasMaxLength(128).IsRequired();
        builder.Property(claim => claim.UserReference).HasMaxLength(128).IsRequired();
        builder.Property(claim => claim.PlanHandle).HasMaxLength(256).IsRequired();
        builder.Property(claim => claim.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
    }
}
