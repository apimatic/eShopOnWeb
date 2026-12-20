using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        builder.ToTable("BillingClaims");
        builder.HasKey(x => x.Key);
        builder.Property(x => x.Key).HasMaxLength(450).IsRequired();
        builder.Property(x => x.Kind).HasMaxLength(32).IsRequired();
        builder.Property(x => x.UserName).HasMaxLength(450).IsRequired();
        builder.Property(x => x.Reference).HasMaxLength(450).IsRequired();
        builder.Property(x => x.PlanHandle).HasMaxLength(256);
        builder.Property(x => x.State).HasMaxLength(32).IsRequired();
    }
}
