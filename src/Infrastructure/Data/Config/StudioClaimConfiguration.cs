using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClaimConfiguration : IEntityTypeConfiguration<StudioClaim>
{
    public void Configure(EntityTypeBuilder<StudioClaim> builder)
    {
        builder.ToTable("StudioClaims");
        builder.HasKey(c => new { c.Kind, c.Key });
        builder.Property(c => c.Kind).HasMaxLength(32).IsRequired();
        builder.Property(c => c.Key).HasMaxLength(256).IsRequired();
        builder.Property(c => c.UserName).HasMaxLength(256).IsRequired();
        builder.Property(c => c.State).HasMaxLength(16).IsRequired();
        builder.Property(c => c.Reference).HasMaxLength(64);
        builder.Property(c => c.Version).IsConcurrencyToken();
        builder.HasIndex(c => new { c.UserName, c.Kind, c.Reference });
    }
}
