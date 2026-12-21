using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class UserSubscriptionConfiguration : IEntityTypeConfiguration<UserSubscription>
{
    public void Configure(EntityTypeBuilder<UserSubscription> builder)
    {
        builder.HasKey(us => us.Id);

        builder.Property(us => us.UserId)
            .IsRequired()
            .HasMaxLength(450);

        builder.Property(us => us.PlanHandle)
            .IsRequired()
            .HasMaxLength(250);

        builder.Property(us => us.State)
            .IsRequired()
            .HasMaxLength(50);

        builder.HasIndex(us => us.MaxioSubscriptionId)
            .IsUnique();

        builder.HasIndex(us => new { us.UserId, us.PlanHandle });
    }
}