using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioClaimConfiguration : IEntityTypeConfiguration<MaxioClaim>
{
    public void Configure(EntityTypeBuilder<MaxioClaim> builder)
    {
        builder.ToTable("MaxioClaims");
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key).HasMaxLength(256).ValueGeneratedNever();
        builder.Property(c => c.Value).HasMaxLength(256);
        builder.Property(c => c.Status).HasMaxLength(32).IsRequired();
    }
}
