using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioWriteClaimConfiguration : IEntityTypeConfiguration<MaxioWriteClaim>
{
    public void Configure(EntityTypeBuilder<MaxioWriteClaim> builder)
    {
        builder.ToTable("MaxioWriteClaim");
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key).HasMaxLength(300).IsRequired();
        builder.Property(c => c.Status).HasMaxLength(20).IsRequired();
    }
}
