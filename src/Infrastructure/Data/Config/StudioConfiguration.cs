using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClaimConfiguration : IEntityTypeConfiguration<StudioClaim>
{
    public void Configure(EntityTypeBuilder<StudioClaim> builder)
    {
        builder.ToTable("StudioClaims");
        builder.HasKey(c => c.ClaimKey);
        builder.Property(c => c.ClaimKey).HasMaxLength(300);
        builder.Property(c => c.Kind).HasMaxLength(40).IsRequired();
        builder.Property(c => c.Username).HasMaxLength(256).IsRequired();
        builder.Property(c => c.State).HasMaxLength(20).IsRequired();
        builder.Property(c => c.BookingId).HasMaxLength(60);
        builder.HasIndex(c => new { c.Username, c.BookingId });
    }
}

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.ToTable("StudioClients");
        builder.HasKey(c => c.Username);
        builder.Property(c => c.Username).HasMaxLength(256);
        builder.Property(c => c.MindbodyClientId).HasMaxLength(60).IsRequired();
    }
}
