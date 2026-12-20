using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        builder.ToTable("SubscriptionClaims");
        builder.HasKey(claim => claim.Id);

        builder.Property(claim => claim.Id).IsRequired().HasMaxLength(400);
        builder.Property(claim => claim.Kind).IsRequired().HasMaxLength(32);
        builder.Property(claim => claim.UserKey).IsRequired().HasMaxLength(256);
        builder.Property(claim => claim.PlanHandle).HasMaxLength(256);
        builder.Property(claim => claim.State).IsRequired().HasMaxLength(32);
        builder.Property(claim => claim.SubscriptionReference).HasMaxLength(256);
        builder.Property(claim => claim.PlanName).HasMaxLength(256);
        builder.Property(claim => claim.SubscriptionState).HasMaxLength(64);
        builder.Property(claim => claim.FailureDetail).HasMaxLength(512);
        builder.Property(claim => claim.CreatedAtUtc).IsRequired();
    }
}
