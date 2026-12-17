using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        builder.ToTable("SubscriptionClaims");

        builder.HasKey(c => c.ClaimKey);

        builder.Property(c => c.ClaimKey)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(c => c.UserId)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(c => c.Kind)
            .IsRequired()
            .HasMaxLength(32);

        builder.Property(c => c.State)
            .IsRequired()
            .HasMaxLength(32);

        builder.Property(c => c.Reference)
            .IsRequired()
            .HasMaxLength(128);

        builder.Property(c => c.ProductHandle)
            .HasMaxLength(128);
    }
}
