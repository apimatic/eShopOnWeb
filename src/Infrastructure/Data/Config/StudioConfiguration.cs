using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.HasKey(c => c.BuyerUserName);
        builder.Property(c => c.BuyerUserName).HasMaxLength(256);
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64).IsRequired();
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.HasKey(b => new { b.BuyerUserName, b.Kind, b.ProviderRef });
        builder.Property(b => b.BuyerUserName).HasMaxLength(256);
        builder.Property(b => b.Kind).HasMaxLength(16);
        builder.Property(b => b.ProviderRef).HasMaxLength(128);
        builder.Property(b => b.MindbodyClientId).HasMaxLength(64);
    }
}

public class StudioCancellationConfiguration : IEntityTypeConfiguration<StudioCancellation>
{
    public void Configure(EntityTypeBuilder<StudioCancellation> builder)
    {
        builder.HasKey(c => new { c.Kind, c.MindbodyBookingId });
        builder.Property(c => c.Kind).HasMaxLength(16);
        builder.Property(c => c.OwnerUserName).HasMaxLength(256);
    }
}
