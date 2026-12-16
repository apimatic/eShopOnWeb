using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentMethodConfiguration : IEntityTypeConfiguration<PaymentMethod>
{
    public void Configure(EntityTypeBuilder<PaymentMethod> builder)
    {
        builder.ToTable("PaymentMethods");
        builder.HasKey(p => p.Id);

        builder.Property(p => p.BuyerId).IsRequired().HasMaxLength(256);
        builder.Property(p => p.ProviderTokenId).IsRequired().HasMaxLength(128);
        builder.Property(p => p.Brand).IsRequired().HasMaxLength(32);
        builder.Property(p => p.Last4).HasMaxLength(4);
        builder.Property(p => p.Expiry).IsRequired().HasMaxLength(10);
        builder.Property(p => p.CardholderName).HasMaxLength(300);
        builder.Property(p => p.Alias).HasMaxLength(100);
        builder.Property(p => p.CardId).HasMaxLength(128);

        builder.HasIndex(p => p.BuyerId);
    }
}
