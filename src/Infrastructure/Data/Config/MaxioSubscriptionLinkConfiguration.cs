using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioSubscriptionLinkConfiguration : IEntityTypeConfiguration<MaxioSubscriptionLink>
{
    public void Configure(EntityTypeBuilder<MaxioSubscriptionLink> builder)
    {
        builder.Property(link => link.UserId)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(link => link.SubscriptionReference)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(link => link.PlanHandle)
            .IsRequired()
            .HasMaxLength(256);

        builder.HasIndex(link => link.SubscriptionReference).IsUnique();
        builder.HasIndex(link => link.MaxioSubscriptionId).IsUnique();
        builder.HasIndex(link => link.UserId);
    }
}
