using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentMethodConfiguration : IEntityTypeConfiguration<PaymentMethod>
{
    public void Configure(EntityTypeBuilder<PaymentMethod> builder)
    {
        builder.ToTable("PaymentMethods");
        builder.HasKey(pm => pm.Id);

        builder.Property(pm => pm.OwnerId)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(pm => pm.CardId)
            .IsRequired()
            .HasMaxLength(255);

        builder.Property(pm => pm.Alias)
            .HasMaxLength(128);

        builder.Property(pm => pm.Last4)
            .HasMaxLength(4);

        builder.Property(pm => pm.Brand)
            .HasMaxLength(64);

        builder.Property(pm => pm.Expiry)
            .HasMaxLength(7);

        builder.Property(pm => pm.CardholderName)
            .HasMaxLength(300);

        builder.HasIndex(pm => pm.OwnerId);
    }
}
