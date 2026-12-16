using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> builder)
    {
        builder.Property(m => m.ShopperId)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(m => m.PayPalPaymentTokenId)
            .IsRequired()
            .HasMaxLength(128);

        builder.Property(m => m.Brand)
            .HasMaxLength(64);

        builder.Property(m => m.Last4)
            .HasMaxLength(8);

        builder.Property(m => m.Expiry)
            .HasMaxLength(16);

        builder.Property(m => m.CardholderName)
            .HasMaxLength(300);

        builder.HasIndex(m => m.ShopperId);
        builder.HasIndex(m => m.PayPalPaymentTokenId);
    }
}
