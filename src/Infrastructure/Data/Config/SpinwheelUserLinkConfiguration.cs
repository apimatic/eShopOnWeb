using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SpinwheelUserLinkConfiguration : IEntityTypeConfiguration<SpinwheelUserLink>
{
    public void Configure(EntityTypeBuilder<SpinwheelUserLink> builder)
    {
        builder.Property(l => l.EShopUserName)
            .IsRequired()
            .HasMaxLength(256);

        builder.HasIndex(l => l.EShopUserName)
            .IsUnique();

        builder.Property(l => l.SpinwheelUserId)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(l => l.ActiveRefreshRequestId)
            .HasMaxLength(256);
    }
}
