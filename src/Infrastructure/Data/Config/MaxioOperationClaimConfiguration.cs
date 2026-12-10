using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioOperationClaimConfiguration : IEntityTypeConfiguration<MaxioOperationClaim>
{
    public void Configure(EntityTypeBuilder<MaxioOperationClaim> builder)
    {
        builder.ToTable("MaxioOperationClaims");
        builder.HasKey(c => new { c.Operation, c.Key });
        builder.Property(c => c.Operation).HasMaxLength(64);
        builder.Property(c => c.Key).HasMaxLength(256);
        builder.Property(c => c.State).IsRequired().HasMaxLength(16);
    }
}
