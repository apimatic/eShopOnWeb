using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientLinkConfiguration : IEntityTypeConfiguration<StudioClientLink>
{
    public void Configure(EntityTypeBuilder<StudioClientLink> builder)
    {
        builder.HasKey(l => l.OwnerKey);
        builder.Property(l => l.OwnerKey).HasMaxLength(256);
        builder.Property(l => l.Version).IsConcurrencyToken();
        builder.Property(l => l.State).IsRequired().HasMaxLength(20);
        builder.Property(l => l.MindbodyClientId).HasMaxLength(64);
        builder.Property(l => l.Email).HasMaxLength(256);
        builder.Property(l => l.FirstName).HasMaxLength(100);
        builder.Property(l => l.LastName).HasMaxLength(100);
    }
}
