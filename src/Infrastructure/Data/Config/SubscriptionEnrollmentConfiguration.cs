using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionEnrollmentConfiguration : IEntityTypeConfiguration<SubscriptionEnrollment>
{
    public void Configure(EntityTypeBuilder<SubscriptionEnrollment> builder)
    {
        // The primary key IS the duplicate-subscribe guard: a second claim for the same shopper is refused by
        // the store (SQL Server and the in-memory provider both enforce primary keys).
        builder.HasKey(e => e.UserKey);

        builder.Property(e => e.UserKey)
            .IsRequired()
            .HasMaxLength(SubscriptionEnrollment.MaxUserKeyLength)
            .ValueGeneratedNever();

        builder.Property(e => e.CustomerReference)
            .IsRequired()
            .HasMaxLength(SubscriptionEnrollment.MaxReferenceLength);

        builder.Property(e => e.SubscriptionReference)
            .IsRequired()
            .HasMaxLength(SubscriptionEnrollment.MaxReferenceLength);

        builder.Property(e => e.PlanHandle)
            .IsRequired()
            .HasMaxLength(SubscriptionEnrollment.MaxPlanHandleLength);

        builder.Property(e => e.State)
            .IsRequired()
            .HasConversion<string>()
            .HasMaxLength(32);

        // Optimistic concurrency: two requests settling the same row cannot silently overwrite each other.
        builder.Property(e => e.UpdatedAt).IsConcurrencyToken();
    }
}
