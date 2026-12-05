using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioClaimConfiguration : IEntityTypeConfiguration<MaxioClaim>
{
    public void Configure(EntityTypeBuilder<MaxioClaim> builder)
    {
        builder.ToTable("MaxioClaim");
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key).HasMaxLength(256).IsRequired();
        builder.Property(c => c.Reference).HasMaxLength(64).IsRequired();
    }
}
