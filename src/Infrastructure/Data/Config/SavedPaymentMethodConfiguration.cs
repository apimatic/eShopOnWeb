using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentMethodAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> builder)
    {
        builder.HasIndex(m => m.BuyerId);
        builder.HasIndex(m => m.ProviderTokenId).IsUnique();
        builder.Property(m => m.BuyerId).HasMaxLength(256).IsRequired();
        builder.Property(m => m.ProviderTokenId).HasMaxLength(64).IsRequired();
        builder.Property(m => m.ProviderCustomerId).HasMaxLength(64);
        builder.Property(m => m.Brand).HasMaxLength(64);
        builder.Property(m => m.LastDigits).HasMaxLength(4);
        builder.Property(m => m.Expiry).HasMaxLength(7);
        builder.Ignore(m => m.IsDeleted);
    }
}
