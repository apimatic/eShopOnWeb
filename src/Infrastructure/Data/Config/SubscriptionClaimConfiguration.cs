using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        builder.ToTable("SubscriptionClaims");

        // The primary key — not a unique index — is the duplicate-claim refusal:
        // primary keys are refused by every EF Core provider, the in-memory one included.
        builder.HasKey(c => c.ClaimKey);

        builder.Property(c => c.ClaimKey)
            .IsRequired()
            .HasMaxLength(512);

        builder.Property(c => c.OwnerUsername)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(c => c.Reference)
            .HasMaxLength(256);

        builder.Property(c => c.State)
            .IsRequired()
            .HasMaxLength(32);

        builder.Property(c => c.CreatedAt)
            .IsRequired();
    }
}