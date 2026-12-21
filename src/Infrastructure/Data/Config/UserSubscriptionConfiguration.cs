using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class UserSubscriptionConfiguration : IEntityTypeConfiguration<UserSubscription>
{
    public void Configure(EntityTypeBuilder<UserSubscription> builder)
    {
        builder.ToTable("UserSubscriptions");

        builder.Property(s => s.Id).UseHiLo("usersubscription_hilo").IsRequired();
        builder.Property(s => s.UserId).IsRequired().HasMaxLength(450);
        builder.Property(s => s.PlanHandle).IsRequired().HasMaxLength(255);
        builder.Property(s => s.MaxioCustomerId).IsRequired();
        builder.Property(s => s.MaxioSubscriptionId).IsRequired();
        builder.Property(s => s.CreatedAtUtc).IsRequired();

        // A shopper can hold at most one local record per plan; this is the
        // database-level backstop for idempotent subscribe requests.
        builder.HasIndex(s => new { s.UserId, s.PlanHandle })
            .IsUnique()
            .HasDatabaseName("IX_UserSubscriptions_UserId_PlanHandle");
        builder.HasIndex(s => s.MaxioSubscriptionId)
            .IsUnique()
            .HasDatabaseName("IX_UserSubscriptions_MaxioSubscriptionId");
    }
}
