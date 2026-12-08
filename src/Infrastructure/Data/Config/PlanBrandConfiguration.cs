using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PlanBrandConfiguration : IEntityTypeConfiguration<PlanBrand>
{
    public void Configure(EntityTypeBuilder<PlanBrand> builder)
    {
        builder.HasKey(p => p.Handle);
        builder.Property(p => p.Handle).HasMaxLength(200).IsRequired();
        builder.Property(p => p.Status).HasMaxLength(20).IsRequired();
    }
}

public class SubscribeClaimConfiguration : IEntityTypeConfiguration<SubscribeClaim>
{
    public void Configure(EntityTypeBuilder<SubscribeClaim> builder)
    {
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).HasMaxLength(450).IsRequired();
    }
}
