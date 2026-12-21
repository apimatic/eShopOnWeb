using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.DebtManagerAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SpinwheelLinkConfiguration : IEntityTypeConfiguration<SpinwheelLink>
{
    public void Configure(EntityTypeBuilder<SpinwheelLink> builder)
    {
        builder.Property(l => l.BuyerId)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(l => l.SpinwheelUserId)
            .IsRequired()
            .HasMaxLength(64);

        builder.Property(l => l.PendingRefreshId)
            .HasMaxLength(64);

        builder.Property(l => l.Version)
            .IsConcurrencyToken();

        // A shopper links one Spinwheel user, and a Spinwheel user belongs to one shopper.
        builder.HasIndex(l => l.BuyerId).IsUnique();
        builder.HasIndex(l => l.SpinwheelUserId).IsUnique();
    }
}
