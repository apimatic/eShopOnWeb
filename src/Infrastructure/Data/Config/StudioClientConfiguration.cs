using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.HasKey(c => c.IdentityKey);
        builder.Property(c => c.IdentityKey).HasMaxLength(256);
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64);
        builder.Property(c => c.State).HasMaxLength(16).IsRequired();
        builder.Property(c => c.CorrelationId).HasMaxLength(64).IsRequired();
    }
}

public class StudioBookingClaimConfiguration : IEntityTypeConfiguration<StudioBookingClaim>
{
    public void Configure(EntityTypeBuilder<StudioBookingClaim> builder)
    {
        builder.HasKey(c => new { c.IdentityKey, c.Kind, c.Target });
        builder.Property(c => c.IdentityKey).HasMaxLength(256);
        builder.Property(c => c.Kind).HasMaxLength(16);
        builder.Property(c => c.Target).HasMaxLength(64);
        builder.Property(c => c.State).HasMaxLength(16).IsRequired();
        builder.Property(c => c.CorrelationId).HasMaxLength(64).IsRequired();
    }
}
