using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientLinkConfiguration : IEntityTypeConfiguration<StudioClientLink>
{
    public void Configure(EntityTypeBuilder<StudioClientLink> builder)
    {
        builder.HasKey(l => l.IdentityName);
        builder.Property(l => l.IdentityName).HasMaxLength(256).IsRequired();
        builder.Property(l => l.MindbodyClientId).HasMaxLength(64).IsRequired();
        builder.Property(l => l.State).HasMaxLength(16).IsRequired();
        builder.Property(l => l.Attempt).IsConcurrencyToken();
    }
}
