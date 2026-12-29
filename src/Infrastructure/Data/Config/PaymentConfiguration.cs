using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class OrderPaymentConfiguration : IEntityTypeConfiguration<OrderPayment>
{
    public void Configure(EntityTypeBuilder<OrderPayment> b)
    {
        b.HasIndex(p => p.OrderId).IsUnique();
        b.Property(p => p.BuyerId).IsRequired().HasMaxLength(256);
        b.Property(p => p.State).IsRequired().HasMaxLength(40);
        b.Property(p => p.InvoiceRef).IsRequired().HasMaxLength(64);
        b.HasIndex(p => p.InvoiceRef);
        b.Property(p => p.Currency).IsRequired().HasMaxLength(8);
        b.Property(p => p.Amount).HasColumnType("decimal(18,2)");
        b.Property(p => p.CapturedAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.PayPalFee).HasColumnType("decimal(18,2)");
        b.Property(p => p.NetAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.RefundedAmount).HasColumnType("decimal(18,2)");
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
        b.HasIndex(r => new { r.OrderId, r.IdempotencyKey }).IsUnique();
        b.Property(r => r.BuyerId).IsRequired().HasMaxLength(256);
        b.Property(r => r.IdempotencyKey).IsRequired().HasMaxLength(128);
        b.Property(r => r.Amount).HasColumnType("decimal(18,2)");
        b.Property(r => r.PayPalRefundId).HasMaxLength(64);
        b.Property(r => r.Status).HasMaxLength(40);
    }
}

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> b)
    {
        b.HasIndex(m => m.VaultId).IsUnique();
        b.HasIndex(m => m.OwnerId);
        b.Property(m => m.VaultId).IsRequired().HasMaxLength(64);
        b.Property(m => m.OwnerId).IsRequired().HasMaxLength(256);
        b.Property(m => m.Brand).HasMaxLength(40);
        b.Property(m => m.LastDigits).HasMaxLength(8);
        b.Property(m => m.Expiry).HasMaxLength(8);
        b.Property(m => m.CardholderName).HasMaxLength(140);
    }
}
