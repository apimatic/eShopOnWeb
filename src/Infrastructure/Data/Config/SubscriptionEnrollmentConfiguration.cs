using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionEnrollmentConfiguration : IEntityTypeConfiguration<SubscriptionEnrollment>
{
    public void Configure(EntityTypeBuilder<SubscriptionEnrollment> builder)
    {
        builder.ToTable("SubscriptionEnrollments");
        builder.HasKey(enrollment => enrollment.Id);
        builder.Property(enrollment => enrollment.Id).HasMaxLength(64).ValueGeneratedNever();
        builder.Property(enrollment => enrollment.UserId).IsRequired().HasMaxLength(450);
        builder.Property(enrollment => enrollment.ProductHandle).IsRequired().HasMaxLength(255);
        builder.Property(enrollment => enrollment.Reference).IsRequired().HasMaxLength(100);
        builder.Property(enrollment => enrollment.Status).IsRequired().HasMaxLength(32);
        builder.Property(enrollment => enrollment.CreatedAt).IsRequired();
        builder.Property(enrollment => enrollment.SubscriptionId).IsRequired(false);
    }
}
