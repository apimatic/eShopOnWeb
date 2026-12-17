using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class UserSubscriptionConfiguration : IEntityTypeConfiguration<UserSubscription>
{
    public void Configure(EntityTypeBuilder<UserSubscription> builder)
    {
        builder.ToTable("UserSubscriptions");

        builder.Property(x => x.UserId)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(x => x.PlanHandle)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(x => x.PlanName)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(x => x.SubscriptionReference)
            .IsRequired()
            .HasMaxLength(512);

        builder.HasIndex(x => x.SubscriptionReference)
            .IsUnique();

        builder.HasIndex(x => new { x.UserId, x.PlanHandle })
            .IsUnique();
    }
}
