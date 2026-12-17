using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionRecordConfiguration : IEntityTypeConfiguration<SubscriptionRecord>
{
    public void Configure(EntityTypeBuilder<SubscriptionRecord> builder)
    {
        builder.Property(record => record.UserIdentity)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(record => record.ProductHandle)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(record => record.ProductName)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(record => record.State)
            .IsRequired()
            .HasMaxLength(64);

        builder.Property(record => record.Currency)
            .HasMaxLength(16);

        builder.Property(record => record.Reference)
            .HasMaxLength(256);

        builder.HasIndex(record => record.MaxioSubscriptionId)
            .IsUnique();

        builder.HasIndex(record => record.UserIdentity);
    }
}
