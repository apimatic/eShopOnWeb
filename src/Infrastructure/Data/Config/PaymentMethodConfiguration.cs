using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentMethodConfiguration : IEntityTypeConfiguration<PaymentMethod>
{
    public void Configure(EntityTypeBuilder<PaymentMethod> builder)
    {
        // Only the vault reference and display data are stored — never the card number or security code.
        builder.Property(m => m.Alias).HasMaxLength(64);
        builder.Property(m => m.CardId).HasMaxLength(255);
        builder.Property(m => m.Last4).HasMaxLength(4);
        builder.Property(m => m.Brand).HasMaxLength(32);
        builder.Property(m => m.Expiry).HasMaxLength(7);
        builder.Property(m => m.ProviderRequestId).HasMaxLength(108);
        builder.Property(m => m.Status).HasConversion<string>().HasMaxLength(16);
    }
}
