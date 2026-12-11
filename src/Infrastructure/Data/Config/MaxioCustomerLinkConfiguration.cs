using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Subscriptions;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioCustomerLinkConfiguration : IEntityTypeConfiguration<MaxioCustomerLink>
{
    public void Configure(EntityTypeBuilder<MaxioCustomerLink> builder)
    {
        builder.HasKey(l => l.UserKey);
        builder.Property(l => l.UserKey).HasMaxLength(256).ValueGeneratedNever();
        builder.Property(l => l.Reference).IsRequired().HasMaxLength(320);
    }
}

public class MaxioSubscriptionClaimConfiguration : IEntityTypeConfiguration<MaxioSubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<MaxioSubscriptionClaim> builder)
    {
        builder.HasKey(l => l.UserKey);
        builder.Property(l => l.UserKey).HasMaxLength(256).ValueGeneratedNever();
        builder.Property(l => l.PlanHandle).IsRequired().HasMaxLength(200);
        builder.Property(l => l.Reference).IsRequired().HasMaxLength(400);
    }
}
