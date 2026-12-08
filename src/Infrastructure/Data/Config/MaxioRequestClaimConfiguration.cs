using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioRequestClaimConfiguration : IEntityTypeConfiguration<MaxioRequestClaim>
{
    public void Configure(EntityTypeBuilder<MaxioRequestClaim> builder)
    {
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key).HasMaxLength(300).IsRequired();
        builder.Property(c => c.State).HasMaxLength(20).IsRequired();
    }
}
