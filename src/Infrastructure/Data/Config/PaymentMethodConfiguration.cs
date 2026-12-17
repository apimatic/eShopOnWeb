using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentMethodConfiguration : IEntityTypeConfiguration<PaymentMethod>
{
    public void Configure(EntityTypeBuilder<PaymentMethod> builder)
    {
        builder.Property(p => p.ShopperId)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(p => p.Provider)
            .IsRequired()
            .HasMaxLength(64);

        builder.Property(p => p.ProviderTokenId)
            .IsRequired()
            .HasMaxLength(255);

        builder.Property(p => p.CardId)
            .HasMaxLength(255);

        builder.Property(p => p.Brand)
            .HasMaxLength(64);

        builder.Property(p => p.Last4)
            .HasMaxLength(4);

        builder.Property(p => p.Expiry)
            .HasMaxLength(7);

        builder.Property(p => p.CardholderName)
            .HasMaxLength(300);

        builder.Property(p => p.Alias)
            .HasMaxLength(128);

        builder.Property(p => p.PayPalCustomerId)
            .HasMaxLength(64);

        builder.HasIndex(p => p.ShopperId);
    }
}
