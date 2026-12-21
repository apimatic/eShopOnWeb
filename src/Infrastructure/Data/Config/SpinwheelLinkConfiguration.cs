using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.DebtAggregate;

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

        builder.Property(l => l.PendingRefreshRequestId)
            .HasMaxLength(64);

        builder.Property(l => l.Version)
            .IsConcurrencyToken();

        builder.Ignore(l => l.HasPendingRefresh);

        builder.HasIndex(l => l.BuyerId).IsUnique();
        builder.HasIndex(l => l.SpinwheelUserId).IsUnique();
    }
}
