using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        builder.ToTable("SubscriptionClaims");

        // The key is the duplicate-refusal point. A primary key is enforced by both SQL Server
        // and the in-memory provider used in development; a unique index would not be.
        builder.HasKey(claim => claim.Key);

        builder.Property(claim => claim.Key)
            .IsRequired()
            .HasMaxLength(512);

        builder.Property(claim => claim.Kind)
            .IsRequired()
            .HasMaxLength(32);

        builder.Property(claim => claim.Reference)
            .IsRequired()
            .HasMaxLength(512);

        builder.Property(claim => claim.Status)
            .IsRequired()
            .HasMaxLength(32);

        builder.Property(claim => claim.ProviderId)
            .HasMaxLength(64);
    }
}
