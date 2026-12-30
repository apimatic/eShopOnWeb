using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public sealed class BillingWriteClaimConfiguration : IEntityTypeConfiguration<BillingWriteClaim>
{
    public void Configure(EntityTypeBuilder<BillingWriteClaim> builder)
    {
        builder.ToTable("BillingWriteClaims");
        builder.HasKey(claim => claim.Id);
        builder.Property(claim => claim.Id).HasMaxLength(64).IsUnicode(false).ValueGeneratedNever();
        builder.Property(claim => claim.Reference).HasMaxLength(40).IsUnicode(false).IsRequired();
    }
}
