using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> builder)
    {
        builder.HasKey(x => x.Id);
        builder.Property(x => x.BuyerId).IsRequired().HasMaxLength(256);
        builder.Property(x => x.PayPalTokenId).IsRequired().HasMaxLength(255);
        builder.Property(x => x.Brand).HasMaxLength(64);
        builder.Property(x => x.LastDigits).HasMaxLength(8);
        builder.Property(x => x.Expiry).HasMaxLength(16);
        builder.Property(x => x.CardholderName).HasMaxLength(300);
    }
}
