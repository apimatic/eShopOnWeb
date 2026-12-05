using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.HasKey(b => b.Id);
        builder.Property(b => b.Id).ValueGeneratedNever();
        builder.Property(b => b.UserKey).IsRequired().HasMaxLength(256);
        builder.Property(b => b.UserName).IsRequired().HasMaxLength(256);
        builder.Property(b => b.Kind).IsRequired().HasMaxLength(20);
        builder.Property(b => b.TargetKey).IsRequired().HasMaxLength(128);
        builder.Property(b => b.Status).IsRequired().HasMaxLength(20);
        builder.Property(b => b.MindbodyClientId).IsRequired().HasMaxLength(64);
        builder.Property(b => b.StartTime).IsRequired().HasMaxLength(40);
        builder.Property(b => b.EndTime).IsRequired().HasMaxLength(40);
        builder.Property(b => b.Version).IsConcurrencyToken();
        builder.HasIndex(b => b.UserKey);
    }
}
