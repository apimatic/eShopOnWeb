using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioCustomerLinkConfiguration : IEntityTypeConfiguration<MaxioCustomerLink>
{
    public void Configure(EntityTypeBuilder<MaxioCustomerLink> builder)
    {
        builder.ToTable("MaxioCustomerLinks");
        builder.HasKey(l => l.UserKey);
        builder.Property(l => l.UserKey).HasMaxLength(450);
        builder.Property(l => l.Reference).HasMaxLength(100).IsRequired();
        builder.Property(l => l.Status).HasMaxLength(20).IsRequired();
    }
}

public class MaxioSubscriptionLinkConfiguration : IEntityTypeConfiguration<MaxioSubscriptionLink>
{
    public void Configure(EntityTypeBuilder<MaxioSubscriptionLink> builder)
    {
        builder.ToTable("MaxioSubscriptionLinks");
        builder.HasKey(l => new { l.UserKey, l.PlanHandle });
        builder.Property(l => l.UserKey).HasMaxLength(450);
        builder.Property(l => l.PlanHandle).HasMaxLength(200);
        builder.Property(l => l.Reference).HasMaxLength(100).IsRequired();
        builder.Property(l => l.Status).HasMaxLength(20).IsRequired();
    }
}
