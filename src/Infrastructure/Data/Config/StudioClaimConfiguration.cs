using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClaimConfiguration : IEntityTypeConfiguration<StudioClaim>
{
    public void Configure(EntityTypeBuilder<StudioClaim> builder)
    {
        builder.ToTable("StudioClaims");
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key).HasMaxLength(300).IsRequired();
        builder.Property(c => c.Kind).HasMaxLength(40).IsRequired();
        builder.Property(c => c.Username).HasMaxLength(256).IsRequired();
        builder.Property(c => c.State).HasMaxLength(20).IsRequired();
        builder.Property(c => c.ExternalId).HasMaxLength(64);
        builder.HasIndex(c => new { c.Username, c.Kind, c.ExternalId });
    }
}
