using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.ToTable("StudioClients");
        builder.HasKey(c => c.UserName);
        builder.Property(c => c.UserName).HasMaxLength(256);
        builder.Property(c => c.NewId).IsRequired().HasMaxLength(64);
        builder.Property(c => c.ClientId).HasMaxLength(64);
        builder.Property(c => c.State).IsRequired().HasMaxLength(16);
        builder.Property(c => c.UpdatedUtc).IsConcurrencyToken();
    }
}

public class StudioBookingClaimConfiguration : IEntityTypeConfiguration<StudioBookingClaim>
{
    public void Configure(EntityTypeBuilder<StudioBookingClaim> builder)
    {
        builder.ToTable("StudioBookingClaims");
        builder.HasKey(c => new { c.UserName, c.TargetKey });
        builder.Property(c => c.UserName).HasMaxLength(256);
        builder.Property(c => c.TargetKey).HasMaxLength(128);
        builder.Property(c => c.Kind).IsRequired().HasMaxLength(16);
        builder.Property(c => c.State).IsRequired().HasMaxLength(16);
        builder.Property(c => c.ClientId).HasMaxLength(64);
        builder.Property(c => c.UpdatedUtc).IsConcurrencyToken();
        builder.HasIndex(c => new { c.Kind, c.MindbodyBookingId });
    }
}

public class StudioCancelClaimConfiguration : IEntityTypeConfiguration<StudioCancelClaim>
{
    public void Configure(EntityTypeBuilder<StudioCancelClaim> builder)
    {
        builder.ToTable("StudioCancelClaims");
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key).HasMaxLength(64);
        builder.Property(c => c.UserName).IsRequired().HasMaxLength(256);
        builder.Property(c => c.State).IsRequired().HasMaxLength(16);
        builder.Property(c => c.UpdatedUtc).IsConcurrencyToken();
    }
}
