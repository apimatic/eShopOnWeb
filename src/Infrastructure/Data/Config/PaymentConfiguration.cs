using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class OrderPaymentConfiguration : IEntityTypeConfiguration<OrderPayment>
{
    public void Configure(EntityTypeBuilder<OrderPayment> b)
    {
        b.HasIndex(p => p.OrderId).IsUnique();
        b.Property(p => p.Ref).IsRequired().HasMaxLength(32);
        b.Property(p => p.Status).IsRequired().HasMaxLength(40);
        b.Property(p => p.Currency).IsRequired().HasMaxLength(3);
        b.Property(p => p.Amount).HasColumnType("decimal(18,2)");
        b.Property(p => p.CapturedAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.PayPalFee).HasColumnType("decimal(18,2)");
        b.Property(p => p.NetAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.PaymentMethodId).HasMaxLength(64);
        b.Property(p => p.CardBrand).HasMaxLength(40);
        b.Property(p => p.CardLastDigits).HasMaxLength(8);
        b.Property(p => p.PayPalOrderId).HasMaxLength(64);
        b.Property(p => p.AuthorizationId).HasMaxLength(64);
        b.Property(p => p.AuthorizationStatus).HasMaxLength(40);
        b.Property(p => p.CaptureId).HasMaxLength(64);
        b.Property(p => p.CaptureStatus).HasMaxLength(40);
    }
}

public class PaymentRefundConfiguration : IEntityTypeConfiguration<PaymentRefund>
{
    public void Configure(EntityTypeBuilder<PaymentRefund> b)
    {
        b.HasIndex(r => r.ScopedKey).IsUnique();
        b.HasIndex(r => r.OrderId);
        b.Property(r => r.ScopedKey).IsRequired().HasMaxLength(128);
        b.Property(r => r.CallerKey).IsRequired().HasMaxLength(128);
        b.Property(r => r.PayPalRefundId).IsRequired().HasMaxLength(64);
        b.Property(r => r.Status).IsRequired().HasMaxLength(40);
        b.Property(r => r.Currency).IsRequired().HasMaxLength(3);
        b.Property(r => r.Amount).HasColumnType("decimal(18,2)");
    }
}

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> b)
    {
        b.HasIndex(m => m.PaymentMethodId).IsUnique();
        b.HasIndex(m => m.OwnerUserName);
        b.Property(m => m.PaymentMethodId).IsRequired().HasMaxLength(64);
        b.Property(m => m.OwnerUserName).IsRequired().HasMaxLength(256);
        b.Property(m => m.VaultTokenId).IsRequired().HasMaxLength(64);
        b.Property(m => m.Brand).HasMaxLength(40);
        b.Property(m => m.LastDigits).HasMaxLength(8);
        b.Property(m => m.Expiry).HasMaxLength(16);
    }
}
