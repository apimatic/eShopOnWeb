using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public sealed class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        builder.HasIndex(x => new { x.SiteId, x.ProviderId, x.NextCheckUtc });
        builder.HasIndex(x => new { x.SiteId, x.ShopperId });
    }
}
