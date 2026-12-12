using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionEnrollmentConfiguration : IEntityTypeConfiguration<SubscriptionEnrollment>
{
    public void Configure(EntityTypeBuilder<SubscriptionEnrollment> builder)
    {
        // The primary key (shopper + plan) IS the duplicate guard against a double-click subscribe.
        builder.HasKey(e => e.EnrollmentKey);

        builder.Property(e => e.EnrollmentKey)
            .HasMaxLength(520);

        builder.Property(e => e.CustomerReference)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(e => e.ProductHandle)
            .IsRequired()
            .HasMaxLength(255);

        builder.Property(e => e.EnrollmentReference)
            .IsRequired()
            .HasMaxLength(64);

        builder.Property(e => e.Status)
            .HasConversion<string>()
            .HasMaxLength(32);

        builder.Property(e => e.Version)
            .IsConcurrencyToken();

        builder.HasIndex(e => e.CustomerReference);
    }
}
