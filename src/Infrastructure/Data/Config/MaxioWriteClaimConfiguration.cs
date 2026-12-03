using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioWriteClaimConfiguration : IEntityTypeConfiguration<MaxioWriteClaim>
{
    public void Configure(EntityTypeBuilder<MaxioWriteClaim> builder)
    {
        builder.ToTable("MaxioWriteClaims");
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key).HasMaxLength(300).IsRequired();
        builder.Property(c => c.ClaimedAtUtc).IsRequired();
    }
}
