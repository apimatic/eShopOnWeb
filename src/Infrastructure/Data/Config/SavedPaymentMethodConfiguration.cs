using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> builder)
    {
        builder.Property(s => s.BuyerId).IsRequired().HasMaxLength(256);
        builder.Property(s => s.PayPalTokenId).IsRequired().HasMaxLength(64);
        builder.Property(s => s.Brand).IsRequired().HasMaxLength(32);
        builder.Property(s => s.Last4).IsRequired().HasMaxLength(4);
        builder.Property(s => s.Expiry).IsRequired().HasMaxLength(16);
        builder.Property(s => s.CardholderName).IsRequired().HasMaxLength(300);
        builder.Property(s => s.Label).HasMaxLength(100);
        builder.HasIndex(s => new { s.BuyerId, s.PayPalTokenId }).IsUnique();
    }
}
