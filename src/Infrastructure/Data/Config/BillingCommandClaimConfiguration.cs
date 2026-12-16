using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingCommandClaimConfiguration : IEntityTypeConfiguration<BillingCommandClaim>
{
    public void Configure(EntityTypeBuilder<BillingCommandClaim> builder)
    {
        builder.HasKey(claim => claim.Key);

        builder.Property(claim => claim.Key)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(claim => claim.Operation)
            .IsRequired()
            .HasMaxLength(64);

        builder.Property(claim => claim.Caller)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(claim => claim.Target)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(claim => claim.IdempotencyKey)
            .IsRequired()
            .HasMaxLength(128);

        builder.Property(claim => claim.CreatedAt)
            .IsRequired();
    }
}
