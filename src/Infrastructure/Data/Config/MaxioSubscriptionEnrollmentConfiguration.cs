using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioSubscriptionEnrollmentConfiguration : IEntityTypeConfiguration<MaxioSubscriptionEnrollment>
{
    public void Configure(EntityTypeBuilder<MaxioSubscriptionEnrollment> builder)
    {
        builder.HasKey(enrollment => enrollment.Id);

        builder.Property(enrollment => enrollment.UserId)
            .IsRequired()
            .HasMaxLength(450);

        builder.Property(enrollment => enrollment.ProductHandle)
            .IsRequired()
            .HasMaxLength(255);

        builder.HasIndex(enrollment => new { enrollment.UserId, enrollment.ProductHandle })
            .IsUnique();
    }
}
