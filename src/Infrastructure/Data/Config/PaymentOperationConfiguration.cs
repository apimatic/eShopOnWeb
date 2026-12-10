using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentOperationConfiguration : IEntityTypeConfiguration<PaymentOperation>
{
    public void Configure(EntityTypeBuilder<PaymentOperation> builder)
    {
        // The claim key IS the primary key: the database refuses a second claim for the same action.
        builder.HasKey(o => o.Key);
        builder.Property(o => o.Key).HasMaxLength(200).ValueGeneratedNever();
        builder.Property(o => o.Kind).IsRequired().HasMaxLength(32);
        builder.Property(o => o.State).HasConversion<string>().HasMaxLength(16);
        builder.Property(o => o.ProviderRequestId).IsRequired().HasMaxLength(108);
        builder.Property(o => o.SecondaryProviderRequestId).HasMaxLength(108);
        builder.Property(o => o.Reference).HasMaxLength(200);
        builder.Property(o => o.ResultReference).HasMaxLength(255);
        builder.Property(o => o.Amount).HasColumnType("decimal(18,2)");
        builder.Property(o => o.UpdatedAt).IsConcurrencyToken();
    }
}
