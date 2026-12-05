using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.HasKey(c => c.Username);
        builder.Property(c => c.Username).HasMaxLength(256);
        builder.Property(c => c.StartedUtc).IsConcurrencyToken();
        builder.Property(c => c.NewId).IsRequired().HasMaxLength(64);
        builder.Property(c => c.State).IsRequired().HasMaxLength(16);
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64);
    }
}

public class StudioClaimConfiguration : IEntityTypeConfiguration<StudioClaim>
{
    public void Configure(EntityTypeBuilder<StudioClaim> builder)
    {
        builder.HasKey(c => c.ClaimKey);
        builder.Property(c => c.ClaimKey).HasMaxLength(450);
        builder.Property(c => c.StartedUtc).IsConcurrencyToken();
        builder.Property(c => c.Kind).IsRequired().HasMaxLength(16);
        builder.Property(c => c.Username).IsRequired().HasMaxLength(256);
        builder.Property(c => c.State).IsRequired().HasMaxLength(16);
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64);
        builder.Property(c => c.Reference).HasMaxLength(64);
        builder.HasIndex(c => new { c.Kind, c.BookingId });
    }
}
