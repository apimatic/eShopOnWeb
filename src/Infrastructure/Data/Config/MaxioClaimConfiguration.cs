using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioClaimConfiguration : IEntityTypeConfiguration<MaxioClaim>
{
    public void Configure(EntityTypeBuilder<MaxioClaim> builder)
    {
        builder.HasKey(c => new { c.Scope, c.Key });
        builder.Property(c => c.Scope).IsRequired().HasMaxLength(40);
        builder.Property(c => c.Key).IsRequired().HasMaxLength(300);
    }
}
