using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionRecordConfiguration : IEntityTypeConfiguration<SubscriptionRecord>
{
    public void Configure(EntityTypeBuilder<SubscriptionRecord> builder)
    {
        builder.HasKey(r => r.Id);

        builder.Property(r => r.UserId)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(r => r.UserReference)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(r => r.SubscriptionReference)
            .IsRequired()
            .HasMaxLength(512);

        builder.Property(r => r.PlanHandle)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(r => r.PlanName)
            .IsRequired()
            .HasMaxLength(512);

        builder.Property(r => r.IntervalUnit)
            .IsRequired()
            .HasMaxLength(32);

        builder.Property(r => r.State)
            .IsRequired()
            .HasMaxLength(64);

        builder.HasIndex(r => r.MaxioSubscriptionId).IsUnique();
        builder.HasIndex(r => r.UserId);
    }
}
