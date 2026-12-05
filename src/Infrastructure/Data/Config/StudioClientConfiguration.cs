using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.HasKey(c => c.Username);
        builder.Property(c => c.Username).HasMaxLength(256);
        builder.Property(c => c.State).HasMaxLength(20).IsRequired();
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64);
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.HasKey(b => new { b.Username, b.Kind, b.Reference });
        builder.Property(b => b.Username).HasMaxLength(256);
        builder.Property(b => b.Kind).HasMaxLength(20);
        builder.Property(b => b.Reference).HasMaxLength(64);
        builder.Property(b => b.State).HasMaxLength(20).IsRequired();
        builder.Property(b => b.ClaimId).IsConcurrencyToken();
    }
}
