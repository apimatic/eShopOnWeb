using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.MaxioBilling;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioSubscriptionLinkConfiguration : IEntityTypeConfiguration<MaxioSubscriptionLink>
{
    public void Configure(EntityTypeBuilder<MaxioSubscriptionLink> builder)
    {
        builder.HasKey(l => new { l.UserId, l.PlanHandle });
        builder.Property(l => l.UserId).HasMaxLength(450);
        builder.Property(l => l.PlanHandle).HasMaxLength(200);
        builder.Property(l => l.Reference).IsRequired().HasMaxLength(700);
        builder.Property(l => l.Status).IsRequired().HasMaxLength(20);
    }
}
