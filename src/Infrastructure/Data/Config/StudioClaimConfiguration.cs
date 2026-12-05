using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClaimConfiguration : IEntityTypeConfiguration<StudioClaim>
{
    public void Configure(EntityTypeBuilder<StudioClaim> builder)
    {
        builder.ToTable("StudioClaims");
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key).HasMaxLength(450);
        builder.Property(c => c.Kind).HasMaxLength(40).IsRequired();
        builder.Property(c => c.Identity).HasMaxLength(256).IsRequired();
        builder.Property(c => c.State).HasMaxLength(20).IsRequired();
        builder.Property(c => c.ResultId).HasMaxLength(100);
        builder.HasIndex(c => new { c.Kind, c.ResultId });
    }
}
