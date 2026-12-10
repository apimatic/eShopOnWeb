using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BuyerConfiguration : IEntityTypeConfiguration<Buyer>
{
    public void Configure(EntityTypeBuilder<Buyer> builder)
    {
        builder.Property(b => b.IdentityGuid).IsRequired().HasMaxLength(256);
        builder.HasIndex(b => b.IdentityGuid).IsUnique();
        builder.Property(b => b.PayPalCustomerId).HasMaxLength(64);

        builder.HasMany(b => b.PaymentMethods).WithOne().HasForeignKey("BuyerId").OnDelete(DeleteBehavior.Cascade);
        builder.Metadata.FindNavigation(nameof(Buyer.PaymentMethods))!.SetPropertyAccessMode(PropertyAccessMode.Field);
    }
}

public class PaymentMethodConfiguration : IEntityTypeConfiguration<PaymentMethod>
{
    public void Configure(EntityTypeBuilder<PaymentMethod> builder)
    {
        // Only the provider vault reference and recognisable, non-sensitive card facts are stored.
        builder.Property(p => p.CardId).IsRequired().HasMaxLength(255);
        builder.Property(p => p.Alias).HasMaxLength(50);
        builder.Property(p => p.Brand).HasMaxLength(32);
        builder.Property(p => p.Last4).HasMaxLength(4);
        builder.Property(p => p.Expiry).HasMaxLength(7);
        builder.Ignore(p => p.IsUsable);
    }
}
