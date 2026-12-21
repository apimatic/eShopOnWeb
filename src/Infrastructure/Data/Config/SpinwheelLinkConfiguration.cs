using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.DebtAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SpinwheelLinkConfiguration : IEntityTypeConfiguration<SpinwheelLink>
{
    public void Configure(EntityTypeBuilder<SpinwheelLink> builder)
    {
        builder.Property(l => l.ShopperName)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(l => l.SpinwheelUserId)
            .IsRequired()
            .HasMaxLength(64);

        // One Spinwheel user per shopper, and one shopper per Spinwheel user.
        builder.HasIndex(l => l.ShopperName).IsUnique();
        builder.HasIndex(l => l.SpinwheelUserId).IsUnique();
    }
}
