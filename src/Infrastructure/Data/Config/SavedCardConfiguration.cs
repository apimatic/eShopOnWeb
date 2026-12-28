using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SavedCardConfiguration : IEntityTypeConfiguration<SavedCard>
{
    public void Configure(EntityTypeBuilder<SavedCard> builder)
    {
        builder.HasIndex(c => c.PaymentMethodId).IsUnique();
        builder.HasIndex(c => c.BuyerId);
        builder.Property(c => c.PaymentMethodId).IsRequired().HasMaxLength(64);
        builder.Property(c => c.BuyerId).IsRequired().HasMaxLength(256);
        builder.Property(c => c.VaultId).IsRequired().HasMaxLength(64);
        builder.Property(c => c.ProcessorCustomerId).IsRequired().HasMaxLength(64);
        builder.Property(c => c.Brand).HasMaxLength(32);
        builder.Property(c => c.LastDigits).HasMaxLength(8);
        builder.Property(c => c.Expiry).HasMaxLength(8);
    }
}
