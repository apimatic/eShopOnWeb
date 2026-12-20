using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionConfiguration : IEntityTypeConfiguration<Subscription>
{
    public void Configure(EntityTypeBuilder<Subscription> builder)
    {
        builder.HasKey(s => s.Id);
        builder.HasIndex(s => new { s.UserId, s.PlanHandle }).IsUnique();

        builder.Property(s => s.UserId).IsRequired().HasMaxLength(256);
        builder.Property(s => s.Reference).IsRequired().HasMaxLength(512);
        builder.Property(s => s.PlanHandle).IsRequired().HasMaxLength(256);
        builder.Property(s => s.PlanName).HasMaxLength(256);
        builder.Property(s => s.State).IsRequired().HasMaxLength(64);
    }
}
