using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionRecordConfiguration : IEntityTypeConfiguration<SubscriptionRecord>
{
    public void Configure(EntityTypeBuilder<SubscriptionRecord> builder)
    {
        builder.ToTable("SubscriptionRecords");

        builder.Property(record => record.UserId)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(record => record.CustomerReference)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(record => record.SubscriptionReference)
            .IsRequired()
            .HasMaxLength(512);

        builder.Property(record => record.ProductHandle)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(record => record.ProductName)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(record => record.State)
            .IsRequired()
            .HasMaxLength(64);

        builder.HasIndex(record => new { record.UserId, record.MaxioSubscriptionId })
            .IsUnique();

        builder.HasIndex(record => record.SubscriptionReference)
            .IsUnique();
    }
}
