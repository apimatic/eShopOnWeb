using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class OrderPaymentConfiguration : IEntityTypeConfiguration<OrderPayment>
{
    public void Configure(EntityTypeBuilder<OrderPayment> b)
    {
        b.HasIndex(p => p.OrderId).IsUnique();
        b.HasIndex(p => p.AuthorizationId);
        b.HasIndex(p => p.CaptureId);
        b.Property(p => p.BuyerId).IsRequired().HasMaxLength(256);
        b.Property(p => p.Reference).IsRequired().HasMaxLength(16);
        b.Property(p => p.Currency).IsRequired().HasMaxLength(3);
        b.Property(p => p.Amount).HasColumnType("decimal(18,2)");
        b.Property(p => p.CapturedAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.PayPalFee).HasColumnType("decimal(18,2)");
        b.Property(p => p.NetAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.RefundedAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.PayPalOrderId).HasMaxLength(64);
        b.Property(p => p.AuthorizationId).HasMaxLength(64);
        b.Property(p => p.CaptureId).HasMaxLength(64);
        b.Property(p => p.AuthorizationStatus).HasMaxLength(32);
        b.Property(p => p.CaptureStatus).HasMaxLength(32);
        b.Property(p => p.VoidStatus).HasMaxLength(32);
        b.Property(p => p.CardBrand).HasMaxLength(32);
        b.Property(p => p.CardLastDigits).HasMaxLength(8);
        b.HasMany(p => p.Refunds).WithOne().HasForeignKey(r => r.OrderPaymentId);
    }
}

public class OrderRefundConfiguration : IEntityTypeConfiguration<OrderRefund>
{
    public void Configure(EntityTypeBuilder<OrderRefund> b)
    {
        b.HasIndex(r => new { r.OrderId, r.IdempotencyKey }).IsUnique();
        b.Property(r => r.IdempotencyKey).IsRequired().HasMaxLength(100);
        b.Property(r => r.Amount).HasColumnType("decimal(18,2)");
        b.Property(r => r.Currency).IsRequired().HasMaxLength(3);
        b.Property(r => r.PayPalRefundId).HasMaxLength(64);
        b.Property(r => r.Status).HasMaxLength(32);
    }
}

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> b)
    {
        b.HasIndex(m => m.PaymentMethodId).IsUnique();
        b.HasIndex(m => m.BuyerId);
        b.Property(m => m.PaymentMethodId).IsRequired().HasMaxLength(64);
        b.Property(m => m.BuyerId).IsRequired().HasMaxLength(256);
        b.Property(m => m.VaultId).IsRequired().HasMaxLength(64);
        b.Property(m => m.CustomerId).HasMaxLength(64);
        b.Property(m => m.Brand).HasMaxLength(32);
        b.Property(m => m.LastDigits).HasMaxLength(8);
        b.Property(m => m.Expiry).HasMaxLength(8);
        b.Property(m => m.HolderName).HasMaxLength(128);
    }
}
