using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClaimConfiguration : IEntityTypeConfiguration<StudioClaim>
{
    public void Configure(EntityTypeBuilder<StudioClaim> builder)
    {
        builder.ToTable("StudioClaims");
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key).HasMaxLength(256);
        builder.Property(c => c.Kind).IsRequired().HasMaxLength(32);
        builder.Property(c => c.Owner).IsRequired().HasMaxLength(256);
        builder.Property(c => c.State).IsRequired().HasMaxLength(16);
        builder.Property(c => c.ProviderId).HasMaxLength(64);
        builder.Property(c => c.ResultJson).HasMaxLength(2000);
        builder.Property(c => c.Version).IsConcurrencyToken();
    }
}
