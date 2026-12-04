using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioWriteClaimConfiguration : IEntityTypeConfiguration<MaxioWriteClaim>
{
    public void Configure(EntityTypeBuilder<MaxioWriteClaim> builder)
    {
        builder.HasKey(c => new { c.Operation, c.Key });
        builder.Property(c => c.Operation).IsRequired().HasMaxLength(40);
        builder.Property(c => c.Key).IsRequired().HasMaxLength(300);
    }
}
