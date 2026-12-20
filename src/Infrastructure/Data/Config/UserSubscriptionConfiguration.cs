using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

/// <summary>
/// Explicit configuration (not an IEntityTypeConfiguration) so the catalog context's
/// assembly scan does not pull subscription entities into its model.
/// </summary>
internal static class UserSubscriptionConfiguration
{
    public static void Configure(EntityTypeBuilder<UserSubscription> builder)
    {
        builder.ToTable("UserSubscriptions");
        builder.HasKey(s => s.Id);

        builder.Property(s => s.UserId).IsRequired().HasMaxLength(450);
        builder.Property(s => s.PlanHandle).IsRequired().HasMaxLength(200);
        builder.Property(s => s.PlanName).IsRequired().HasMaxLength(200);
        builder.Property(s => s.Reference).IsRequired().HasMaxLength(450);
        builder.Property(s => s.State).HasMaxLength(50);
        builder.Property(s => s.PriceInCents).IsRequired();

        // A user can hold at most one subscription per plan. This unique constraint is the
        // last line of defence against concurrent double-clicks on POST /api/subscriptions.
        builder.HasIndex(s => new { s.UserId, s.PlanHandle }).IsUnique();
        builder.HasIndex(s => s.Reference).IsUnique();
    }
}
