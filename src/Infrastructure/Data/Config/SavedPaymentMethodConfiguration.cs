using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> builder)
    {
        builder.Property(m => m.OwnerId)
            .IsRequired()
            .HasMaxLength(256);
        builder.Property(m => m.PayPalPaymentTokenId)
            .IsRequired()
            .HasMaxLength(256);
        builder.Property(m => m.Brand)
            .IsRequired()
            .HasMaxLength(64);
        builder.Property(m => m.Last4)
            .IsRequired()
            .HasMaxLength(4);
        builder.Property(m => m.Expiry)
            .IsRequired()
            .HasMaxLength(16);

        builder.HasIndex(m => m.OwnerId);
        builder.HasIndex(m => m.PayPalPaymentTokenId);
    }
}
