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
        builder.Property(c => c.Key).HasMaxLength(400).IsRequired();
        builder.Property(c => c.Kind).HasMaxLength(32).IsRequired();
        builder.Property(c => c.ClientKey).HasMaxLength(256).IsRequired();
        builder.Property(c => c.Status).HasMaxLength(16).IsRequired();
        builder.Property(c => c.Result).HasMaxLength(200);
        builder.Property(c => c.Data).HasMaxLength(2000);
        builder.Property(c => c.ClaimedAtUtc).IsRequired();
        builder.Property(c => c.UpdatedAtUtc).IsRequired();
        builder.HasIndex(c => new { c.ClientKey, c.Kind });
    }
}
