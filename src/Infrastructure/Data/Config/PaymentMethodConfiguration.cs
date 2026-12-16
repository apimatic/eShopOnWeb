using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentMethodConfiguration : IEntityTypeConfiguration<PaymentMethod>
{
    public void Configure(EntityTypeBuilder<PaymentMethod> builder)
    {
        builder.ToTable("PaymentMethods");

        builder.Property(p => p.OwnerId)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(p => p.CardId)
            .IsRequired()
            .HasMaxLength(255);

        builder.Property(p => p.Provider)
            .HasMaxLength(50);

        builder.Property(p => p.Brand)
            .HasMaxLength(50);

        builder.Property(p => p.Last4)
            .HasMaxLength(4);

        builder.Property(p => p.Expiry)
            .HasMaxLength(7);

        builder.Property(p => p.CardHolderName)
            .HasMaxLength(300);

        builder.Property(p => p.Alias)
            .HasMaxLength(100);

        builder.HasIndex(p => new { p.OwnerId, p.CardId });
    }
}
