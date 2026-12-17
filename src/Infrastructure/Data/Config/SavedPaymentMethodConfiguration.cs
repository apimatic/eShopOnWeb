using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> builder)
    {
        builder.Property(m => m.BuyerId)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(m => m.Provider)
            .IsRequired()
            .HasMaxLength(50);

        builder.Property(m => m.VaultId)
            .IsRequired()
            .HasMaxLength(255);

        builder.Property(m => m.PayPalCustomerId)
            .HasMaxLength(64);

        builder.Property(m => m.CardholderName)
            .IsRequired()
            .HasMaxLength(300);

        builder.Property(m => m.Brand)
            .HasMaxLength(50);

        builder.Property(m => m.LastDigits)
            .IsRequired()
            .HasMaxLength(4);

        builder.Property(m => m.Expiry)
            .HasMaxLength(20);

        builder.Property(m => m.CardType)
            .HasMaxLength(50);

        builder.HasIndex(m => m.BuyerId);
        builder.HasIndex(m => m.VaultId);
    }
}
