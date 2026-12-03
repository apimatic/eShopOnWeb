using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClaimConfiguration : IEntityTypeConfiguration<StudioClaim>
{
    public void Configure(EntityTypeBuilder<StudioClaim> builder)
    {
        builder.ToTable("StudioClaim");
        builder.HasKey(c => c.ClaimKey);
        builder.Property(c => c.ClaimKey).HasMaxLength(450).IsRequired();
        builder.Property(c => c.Status).HasMaxLength(20).IsRequired();
    }
}
