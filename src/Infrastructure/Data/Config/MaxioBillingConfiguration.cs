using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public sealed class MaxioCustomerMappingConfiguration : IEntityTypeConfiguration<MaxioCustomerMapping>
{
    public void Configure(EntityTypeBuilder<MaxioCustomerMapping> builder)
    {
        builder.HasKey(mapping => mapping.ClaimKey);
        builder.Property(mapping => mapping.ClaimKey).HasMaxLength(64).IsRequired();
        builder.Property(mapping => mapping.SiteKey).HasMaxLength(64).IsRequired();
        builder.Property(mapping => mapping.UserId).HasMaxLength(450).IsRequired();
        builder.Property(mapping => mapping.Status).HasMaxLength(32).IsRequired();
        builder.Property(mapping => mapping.Version).IsConcurrencyToken();
    }
}

public sealed class MaxioSubscriptionClaimConfiguration : IEntityTypeConfiguration<MaxioSubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<MaxioSubscriptionClaim> builder)
    {
        builder.HasKey(claim => claim.ClaimKey);
        builder.Property(claim => claim.ClaimKey).HasMaxLength(64).IsRequired();
        builder.Property(claim => claim.SiteKey).HasMaxLength(64).IsRequired();
        builder.Property(claim => claim.UserId).HasMaxLength(450).IsRequired();
        builder.Property(claim => claim.PlanHandle).HasMaxLength(255).IsRequired();
        builder.Property(claim => claim.MaxioReference).HasMaxLength(36).IsRequired();
        builder.Property(claim => claim.Status).HasMaxLength(32).IsRequired();
        builder.Property(claim => claim.Version).IsConcurrencyToken();
    }
}
