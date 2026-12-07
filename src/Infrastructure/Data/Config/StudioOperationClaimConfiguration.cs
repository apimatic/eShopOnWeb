using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioOperationClaimConfiguration : IEntityTypeConfiguration<StudioOperationClaim>
{
    public void Configure(EntityTypeBuilder<StudioOperationClaim> builder)
    {
        builder.ToTable("StudioOperationClaims");
        builder.HasKey(claim => claim.ClaimKey);
        builder.Property(claim => claim.ClaimKey).HasMaxLength(128).IsRequired();
        builder.Property(claim => claim.Username).HasMaxLength(256).IsRequired();
        builder.Property(claim => claim.Operation).HasMaxLength(64).IsRequired();
        builder.Property(claim => claim.Status).HasMaxLength(32).IsRequired();
    }
}
