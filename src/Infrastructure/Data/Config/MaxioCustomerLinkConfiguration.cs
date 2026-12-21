using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioCustomerLinkConfiguration : IEntityTypeConfiguration<MaxioCustomerLink>
{
    public void Configure(EntityTypeBuilder<MaxioCustomerLink> builder)
    {
        builder.ToTable("MaxioCustomerLinks");
        builder.HasKey(l => l.BuyerId);
        builder.Property(l => l.BuyerId).HasMaxLength(256).ValueGeneratedNever();
    }
}

public class MaxioSubscriptionClaimConfiguration : IEntityTypeConfiguration<MaxioSubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<MaxioSubscriptionClaim> builder)
    {
        builder.ToTable("MaxioSubscriptionClaims");
        builder.HasKey(c => new { c.BuyerId, c.PlanHandle });
        builder.Property(c => c.BuyerId).HasMaxLength(256);
        builder.Property(c => c.PlanHandle).HasMaxLength(256);
        builder.Property(c => c.Reference).IsRequired().HasMaxLength(512);
    }
}
