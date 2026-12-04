using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.Infrastructure.Data.Studio;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClaimConfiguration : IEntityTypeConfiguration<StudioClaim>
{
    public void Configure(EntityTypeBuilder<StudioClaim> builder)
    {
        builder.ToTable("StudioClaims");
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key).HasMaxLength(450).ValueGeneratedNever();
        builder.Property(c => c.Owner).IsRequired().HasMaxLength(256);
        builder.Property(c => c.State).IsRequired().HasMaxLength(16);
        builder.Property(c => c.UpdatedUtc).IsConcurrencyToken();
    }
}
