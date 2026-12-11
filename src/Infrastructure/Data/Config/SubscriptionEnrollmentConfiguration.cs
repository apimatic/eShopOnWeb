using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionEnrollmentConfiguration : IEntityTypeConfiguration<SubscriptionEnrollment>
{
    public void Configure(EntityTypeBuilder<SubscriptionEnrollment> builder)
    {
        // Composite primary key = duplicate-claim guard for (user, plan); enforced even by the in-memory provider.
        builder.HasKey(e => new { e.UserReference, e.PlanHandle });

        builder.Property(e => e.UserReference)
            .HasMaxLength(256);

        builder.Property(e => e.PlanHandle)
            .HasMaxLength(256);

        builder.Property(e => e.SubscriptionReference)
            .IsRequired()
            .HasMaxLength(64);

        builder.HasIndex(e => e.SubscriptionReference)
            .IsUnique();

        builder.Property(e => e.Status)
            .HasConversion<string>()
            .HasMaxLength(32);

        // Optimistic concurrency: taking over or releasing a stale claim fails for all but one caller.
        builder.Property(e => e.UpdatedAt)
            .IsConcurrencyToken();
    }
}
