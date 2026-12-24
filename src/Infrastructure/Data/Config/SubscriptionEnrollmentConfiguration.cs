using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionEnrollmentConfiguration : IEntityTypeConfiguration<SubscriptionEnrollment>
{
    public void Configure(EntityTypeBuilder<SubscriptionEnrollment> builder)
    {
        builder.ToTable("SubscriptionEnrollments");

        builder.HasKey(e => e.Id);

        builder.Property(e => e.UserId)
            .IsRequired()
            .HasMaxLength(450);

        builder.Property(e => e.CustomerReference)
            .IsRequired()
            .HasMaxLength(255);

        builder.Property(e => e.SubscriptionReference)
            .IsRequired()
            .HasMaxLength(255);

        builder.Property(e => e.PlanHandle)
            .IsRequired()
            .HasMaxLength(255);

        builder.Property(e => e.PlanName)
            .IsRequired()
            .HasMaxLength(255);

        builder.Property(e => e.Currency)
            .IsRequired()
            .HasMaxLength(10);

        builder.Property(e => e.IntervalUnit)
            .IsRequired()
            .HasMaxLength(20);

        builder.Property(e => e.State)
            .IsRequired()
            .HasMaxLength(50);

        builder.HasIndex(e => new { e.UserId, e.PlanHandle }).IsUnique();
        builder.HasIndex(e => e.MaxioSubscriptionId).IsUnique();
        builder.HasIndex(e => e.SubscriptionReference).IsUnique();
    }
}