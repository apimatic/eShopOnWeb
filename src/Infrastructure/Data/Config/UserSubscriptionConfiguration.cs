using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class UserSubscriptionConfiguration : IEntityTypeConfiguration<UserSubscription>
{
    public void Configure(EntityTypeBuilder<UserSubscription> builder)
    {
        builder.ToTable("UserSubscriptions");
        builder.HasKey(x => x.Id);

        builder.Property(x => x.UserReference).IsRequired().HasMaxLength(256);
        builder.Property(x => x.SubscriptionReference).IsRequired().HasMaxLength(256);
        builder.Property(x => x.ProductHandle).IsRequired().HasMaxLength(128);

        // One local idempotency record per user and plan; Maxio subscription ids are unique too.
        builder.HasIndex(x => new { x.UserReference, x.ProductHandle }).IsUnique();
        builder.HasIndex(x => x.MaxioSubscriptionId).IsUnique();
    }
}
