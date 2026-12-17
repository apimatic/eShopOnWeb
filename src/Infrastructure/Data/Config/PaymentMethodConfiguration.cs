using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentMethodConfiguration : IEntityTypeConfiguration<PaymentMethod>
{
    public void Configure(EntityTypeBuilder<PaymentMethod> builder)
    {
        builder.Property(m => m.BuyerId)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(m => m.CardId)
            .IsRequired()
            .HasMaxLength(255);

        builder.Property(m => m.Brand)
            .HasMaxLength(50);

        builder.Property(m => m.Last4)
            .HasMaxLength(4);

        builder.Property(m => m.Expiry)
            .HasMaxLength(10);

        builder.Property(m => m.CardholderName)
            .HasMaxLength(300);

        builder.Property(m => m.Alias)
            .HasMaxLength(300);

        builder.HasIndex(m => new { m.BuyerId, m.DeletedAt });
    }
}
