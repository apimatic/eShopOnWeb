using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SavedCardConfiguration : IEntityTypeConfiguration<SavedCard>
{
    public void Configure(EntityTypeBuilder<SavedCard> builder)
    {
        builder.HasKey(c => c.Id);
        builder.Property(c => c.BuyerId).HasMaxLength(256).IsRequired();
        builder.Property(c => c.PayPalVaultId).HasMaxLength(255).IsRequired();
        builder.Property(c => c.PayPalCustomerId).HasMaxLength(64);
        builder.Property(c => c.Brand).HasMaxLength(64);
        builder.Property(c => c.Last4).HasMaxLength(4).IsRequired();
        builder.Property(c => c.Expiry).HasMaxLength(16);
        builder.Property(c => c.CardholderName).HasMaxLength(300);
        builder.HasIndex(c => new { c.BuyerId, c.PayPalVaultId });
    }
}
