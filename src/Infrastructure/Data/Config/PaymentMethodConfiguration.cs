using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentMethodConfiguration : IEntityTypeConfiguration<PaymentMethod>
{
    public void Configure(EntityTypeBuilder<PaymentMethod> builder)
    {
        builder.ToTable("PaymentMethods");

        builder.Property(m => m.OwnerId)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(m => m.CardId)
            .IsRequired()
            .HasMaxLength(255);

        builder.Property(m => m.Alias)
            .HasMaxLength(100);

        builder.Property(m => m.Last4)
            .HasMaxLength(4);

        builder.Property(m => m.Brand)
            .HasMaxLength(50);

        builder.Property(m => m.Expiry)
            .HasMaxLength(7);

        builder.Property(m => m.Provider)
            .IsRequired()
            .HasMaxLength(50);

        builder.HasIndex(m => m.OwnerId);
        builder.HasIndex(m => m.CardId).IsUnique();
    }
}
