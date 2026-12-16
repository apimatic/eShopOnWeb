using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> builder)
    {
        builder.HasKey(p => p.Id);

        builder.Property(p => p.Id).HasMaxLength(64);
        builder.Property(p => p.OwnerId).IsRequired().HasMaxLength(256);
        builder.Property(p => p.PayPalVaultId).IsRequired().HasMaxLength(128);
        builder.Property(p => p.PayPalCustomerId).HasMaxLength(128);
        builder.Property(p => p.CardholderName).HasMaxLength(300);
        builder.Property(p => p.Brand).HasMaxLength(64);
        builder.Property(p => p.Last4).HasMaxLength(4);
        builder.Property(p => p.Expiry).HasMaxLength(16);

        builder.HasIndex(p => p.OwnerId);
    }
}
