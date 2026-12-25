using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        builder.HasKey(x => new { x.UserId, x.Kind, x.ProductHandle });
        builder.Property(x => x.UserId).HasMaxLength(128).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.Kind).HasMaxLength(20).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.ProductHandle).HasMaxLength(200).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.Reference).HasMaxLength(128).IsRequired();
        builder.Property(x => x.State).HasMaxLength(20).IsRequired();
        builder.Property(x => x.LeaseToken).HasMaxLength(64);
        builder.Property(x => x.Version).IsConcurrencyToken();
    }
}
