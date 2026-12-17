using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Subscriptions;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioCustomerRecordConfiguration : IEntityTypeConfiguration<MaxioCustomerRecord>
{
    public void Configure(EntityTypeBuilder<MaxioCustomerRecord> builder)
    {
        builder.HasKey(c => c.Reference);
        builder.Property(c => c.Reference).HasMaxLength(256).IsRequired();
        builder.Property(c => c.Status).HasMaxLength(32).IsRequired();
    }
}
