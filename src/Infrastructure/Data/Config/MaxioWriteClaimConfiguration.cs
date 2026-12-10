using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioWriteClaimConfiguration : IEntityTypeConfiguration<MaxioWriteClaim>
{
    public void Configure(EntityTypeBuilder<MaxioWriteClaim> builder)
    {
        builder.ToTable("MaxioWriteClaim");
        builder.HasKey(c => new { c.Scope, c.Key });
        builder.Property(c => c.Scope).HasMaxLength(64).IsRequired();
        builder.Property(c => c.Key).HasMaxLength(256).IsRequired();
        builder.Property(c => c.ClaimId).HasMaxLength(64).IsRequired();
    }
}
