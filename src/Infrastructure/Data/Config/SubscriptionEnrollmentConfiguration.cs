using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionEnrollmentConfiguration : IEntityTypeConfiguration<SubscriptionEnrollment>
{
    public void Configure(EntityTypeBuilder<SubscriptionEnrollment> builder)
    {
        builder.ToTable("SubscriptionEnrollments");

        // The claim: one row per shopper per product family, refused by the primary key for a second request.
        builder.HasKey(e => e.EnrollmentKey);
        builder.Property(e => e.EnrollmentKey)
            .HasMaxLength(512)
            .ValueGeneratedNever();

        builder.Property(e => e.CustomerReference).IsRequired().HasMaxLength(256);
        builder.Property(e => e.ProductFamilyHandle).IsRequired().HasMaxLength(256);
        builder.Property(e => e.PlanHandle).IsRequired().HasMaxLength(256);
        builder.Property(e => e.SubscriptionReference).IsRequired().HasMaxLength(256);
        builder.Property(e => e.Status).IsRequired();
        builder.Property(e => e.ConcurrencyStamp).IsConcurrencyToken();

        builder.HasIndex(e => e.CustomerReference);
        builder.HasIndex(e => e.SubscriptionReference).IsUnique();
    }
}
