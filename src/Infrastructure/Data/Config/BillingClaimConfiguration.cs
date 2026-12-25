using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public sealed class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        builder.HasKey(x => x.Reference);
        builder.Property(x => x.Reference).HasMaxLength(80).IsUnicode(false).ValueGeneratedNever();
        builder.Property(x => x.SiteScope).HasMaxLength(64).IsUnicode(false).IsRequired();
        builder.Property(x => x.UserId).HasMaxLength(128).IsRequired();
        builder.Property(x => x.PlanHandle).HasMaxLength(128);
        builder.Property(x => x.ResourceId).IsConcurrencyToken();
        builder.HasIndex(x => new { x.SiteScope, x.ResourceId, x.NextCheckAt });
        builder.HasIndex(x => new { x.SiteScope, x.UserId });
    }
}
