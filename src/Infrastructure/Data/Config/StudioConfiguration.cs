using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientLinkConfiguration : IEntityTypeConfiguration<StudioClientLink>
{
    public void Configure(EntityTypeBuilder<StudioClientLink> builder)
    {
        builder.ToTable("StudioClientLinks");
        builder.HasKey(l => l.UserId);
        builder.Property(l => l.UserId).HasMaxLength(450).IsRequired();
        builder.Property(l => l.NewId).HasMaxLength(64).IsRequired();
        builder.Property(l => l.State).HasMaxLength(16).IsRequired();
        builder.Property(l => l.ClientId).HasMaxLength(64);
    }
}

public class StudioOperationClaimConfiguration : IEntityTypeConfiguration<StudioOperationClaim>
{
    public void Configure(EntityTypeBuilder<StudioOperationClaim> builder)
    {
        builder.ToTable("StudioOperationClaims");
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key).HasMaxLength(200).IsRequired();
        builder.Property(c => c.ClientId).HasMaxLength(64).IsRequired();
        builder.Property(c => c.State).HasMaxLength(16).IsRequired();
    }
}
