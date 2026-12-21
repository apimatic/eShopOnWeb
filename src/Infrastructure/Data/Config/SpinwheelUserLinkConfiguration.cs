using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.DebtManagerAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SpinwheelUserLinkConfiguration : IEntityTypeConfiguration<SpinwheelUserLink>
{
    public void Configure(EntityTypeBuilder<SpinwheelUserLink> builder)
    {
        builder.Property(l => l.BuyerId)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(l => l.SpinwheelUserId)
            .IsRequired()
            .HasMaxLength(64);

        builder.HasIndex(l => l.BuyerId).IsUnique();
        builder.HasIndex(l => l.SpinwheelUserId).IsUnique();
    }
}
