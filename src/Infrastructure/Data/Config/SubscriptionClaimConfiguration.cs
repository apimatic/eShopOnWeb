using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        // The primary key IS the duplicate-prevention claim: every provider (in-memory included) refuses a second insert.
        builder.HasKey(c => c.ClaimKey);

        builder.Property(c => c.ClaimKey)
            .HasMaxLength(512);

        builder.Property(c => c.UserName)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(c => c.ProductFamilyHandle)
            .IsRequired()
            .HasMaxLength(255);

        builder.Property(c => c.PlanHandle)
            .IsRequired()
            .HasMaxLength(255);

        builder.Property(c => c.Reference)
            .IsRequired()
            .HasMaxLength(64);

        builder.Property(c => c.State)
            .HasConversion<string>()
            .HasMaxLength(16);

        builder.Property(c => c.Version)
            .IsConcurrencyToken();

        builder.HasIndex(c => c.UserName);
    }
}
