using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioOperationClaimConfiguration : IEntityTypeConfiguration<MaxioOperationClaim>
{
    public void Configure(EntityTypeBuilder<MaxioOperationClaim> builder)
    {
        builder.ToTable("MaxioOperationClaims");
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key).HasMaxLength(256);
        builder.Property(c => c.State).IsRequired().HasMaxLength(16);
        builder.Property(c => c.Reference).IsRequired().HasMaxLength(256);
    }
}
