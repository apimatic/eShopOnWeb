using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionEnrollmentConfiguration : IEntityTypeConfiguration<SubscriptionEnrollment>
{
    public void Configure(EntityTypeBuilder<SubscriptionEnrollment> builder)
    {
        builder.Property(x => x.Site).HasMaxLength(100).IsRequired();
        builder.Property(x => x.Family).HasMaxLength(100).IsRequired();
        builder.Property(x => x.UserId).HasMaxLength(128).IsRequired();
        builder.Property(x => x.ProductHandle).HasMaxLength(100).IsRequired();
        builder.Property(x => x.Reference).HasMaxLength(64).IsRequired();
        builder.HasIndex(x => new { x.Site, x.Family, x.UserId, x.ProductHandle }).IsUnique();
        builder.HasIndex(x => x.Reference).IsUnique();
    }
}
