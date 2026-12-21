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

        builder.Property(l => l.RefreshRequestId)
            .HasMaxLength(64);

        // One link per shopper, and one shopper per Spinwheel user.
        builder.HasIndex(l => l.BuyerId).IsUnique();
        builder.HasIndex(l => l.SpinwheelUserId).IsUnique();
    }
}
