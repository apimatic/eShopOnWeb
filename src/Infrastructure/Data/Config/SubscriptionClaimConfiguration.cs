using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionBilling;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        builder.ToTable("SubscriptionClaims");

        // The primary key is what refuses a second concurrent claim in both the
        // in-memory provider and a relational provider.
        builder.HasKey(claim => claim.UserId);

        builder.Property(claim => claim.UserId)
            .IsRequired()
            .HasMaxLength(450);

        builder.Property(claim => claim.CustomerReference).IsRequired().HasMaxLength(512);
        builder.Property(claim => claim.SubscriptionReference).IsRequired().HasMaxLength(512);
        builder.Property(claim => claim.PlanHandle).HasMaxLength(200);
        builder.Property(claim => claim.LastFailure).HasMaxLength(1000);
    }
}
