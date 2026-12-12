using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionEnrollmentConfiguration : IEntityTypeConfiguration<SubscriptionEnrollment>
{
    public void Configure(EntityTypeBuilder<SubscriptionEnrollment> builder)
    {
        // The composite primary key is the duplicate guard: a second claim for the same
        // (user, plan) is refused by the store, in-memory provider included.
        builder.HasKey(e => new { e.UserReference, e.PlanHandle });

        builder.Property(e => e.UserReference).IsRequired().HasMaxLength(256);
        builder.Property(e => e.PlanHandle).IsRequired().HasMaxLength(256);
        builder.Property(e => e.Status).IsRequired().HasConversion<string>().HasMaxLength(32);
        builder.Property(e => e.SubscriptionReference).IsRequired().HasMaxLength(64);
        builder.Property(e => e.ConcurrencyStamp).IsRequired().HasMaxLength(64).IsConcurrencyToken();

        builder.HasIndex(e => e.SubscriptionReference).IsUnique();
    }
}
