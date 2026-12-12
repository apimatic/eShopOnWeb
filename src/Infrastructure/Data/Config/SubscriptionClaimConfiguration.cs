using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        builder.ToTable("SubscriptionClaims");

        // The composite primary key is the duplicate guard for "user X subscribes to plan H".
        builder.HasKey(c => new { c.CustomerReference, c.PlanHandle });

        builder.Property(c => c.CustomerReference)
            .HasMaxLength(64)
            .IsRequired();

        builder.Property(c => c.PlanHandle)
            .HasMaxLength(255)
            .IsRequired();

        builder.Property(c => c.SubscriptionReference)
            .HasMaxLength(255)
            .IsRequired();

        builder.HasIndex(c => c.SubscriptionReference)
            .IsUnique();

        builder.Property(c => c.State)
            .HasConversion<string>()
            .HasMaxLength(16)
            .IsRequired();
    }
}
