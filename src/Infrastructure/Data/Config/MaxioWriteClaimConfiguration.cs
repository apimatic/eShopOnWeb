using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioWriteClaimConfiguration : IEntityTypeConfiguration<MaxioWriteClaim>
{
    public void Configure(EntityTypeBuilder<MaxioWriteClaim> builder)
    {
        builder.ToTable("MaxioWriteClaims");
        builder.HasKey(c => c.ClaimKey);
        builder.Property(c => c.ClaimKey).HasMaxLength(200).IsRequired();
        builder.Property(c => c.ClaimedAtUtc).IsRequired().IsConcurrencyToken();
    }
}
