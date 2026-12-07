using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientLinkConfiguration : IEntityTypeConfiguration<StudioClientLink>
{
    public void Configure(EntityTypeBuilder<StudioClientLink> builder)
    {
        builder.ToTable("StudioClientLinks");
        builder.HasKey(link => link.Username);
        builder.Property(link => link.Username).HasMaxLength(256).IsRequired();
        builder.Property(link => link.ClientId).HasMaxLength(64).IsRequired();
        builder.Property(link => link.HomeLocationId).IsRequired();
    }
}
