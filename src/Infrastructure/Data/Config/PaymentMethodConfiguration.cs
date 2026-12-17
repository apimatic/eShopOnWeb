using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentMethodConfiguration : IEntityTypeConfiguration<PaymentMethod>
{
    public void Configure(EntityTypeBuilder<PaymentMethod> builder)
    {
        builder.Property(pm => pm.OwnerId)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(pm => pm.ProviderTokenId)
            .IsRequired()
            .HasMaxLength(255);

        builder.Property(pm => pm.CardId)
            .HasMaxLength(255);

        builder.Property(pm => pm.Alias)
            .HasMaxLength(255);

        builder.Property(pm => pm.Brand)
            .HasMaxLength(64);

        builder.Property(pm => pm.Last4)
            .HasMaxLength(4);

        builder.Property(pm => pm.CardholderName)
            .HasMaxLength(300);

        builder.HasIndex(pm => new { pm.OwnerId, pm.ProviderTokenId })
            .IsUnique();
    }
}
