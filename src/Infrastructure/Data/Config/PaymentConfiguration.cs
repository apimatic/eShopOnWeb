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
        b.Property(p => p.Reference).IsRequired().HasMaxLength(16);
        b.Property(p => p.Currency).IsRequired().HasMaxLength(3);
        b.Property(p => p.Amount).HasColumnType("decimal(18,2)");
        b.Property(p => p.CapturedAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.PayPalFee).HasColumnType("decimal(18,2)");
        b.Property(p => p.NetAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.RefundedAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.PayPalOrderId).HasMaxLength(64);
        b.Property(p => p.AuthorizationId).HasMaxLength(64);
        b.Property(p => p.AuthorizationStatus).HasMaxLength(32);
        b.Property(p => p.PayPalOrderStatus).HasMaxLength(32);
        b.Property(p => p.CardBrand).HasMaxLength(32);
        b.Property(p => p.CardLast4).HasMaxLength(8);
        b.Property(p => p.CaptureId).HasMaxLength(64);
        b.Property(p => p.CaptureStatus).HasMaxLength(32);
        b.Property(p => p.LastError).HasMaxLength(500);
        b.HasMany(p => p.Refunds).WithOne().HasForeignKey(r => r.OrderPaymentId);
    }
}

public class PaymentRefundConfiguration : IEntityTypeConfiguration<PaymentRefund>
{
    public void Configure(EntityTypeBuilder<PaymentRefund> b)
    {
        b.HasIndex(r => new { r.OrderPaymentId, r.IdempotencyKey }).IsUnique();
        b.Property(r => r.IdempotencyKey).IsRequired().HasMaxLength(200);
        b.Property(r => r.PayPalRefundId).IsRequired().HasMaxLength(64);
        b.Property(r => r.Status).HasMaxLength(32);
        b.Property(r => r.Amount).HasColumnType("decimal(18,2)");
    }
}

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> b)
    {
        b.HasKey(m => m.Id);
        b.Property(m => m.Id).HasMaxLength(36);
        b.HasIndex(m => m.BuyerId);
        b.Property(m => m.BuyerId).IsRequired().HasMaxLength(256);
        b.Property(m => m.PayPalCustomerId).IsRequired().HasMaxLength(64);
        b.Property(m => m.PayPalTokenId).IsRequired().HasMaxLength(64);
        b.Property(m => m.Brand).HasMaxLength(32);
        b.Property(m => m.Last4).HasMaxLength(8);
        b.Property(m => m.Expiry).HasMaxLength(8);
        b.Property(m => m.NameOnCard).HasMaxLength(140);
        b.Property(m => m.RequestKey).HasMaxLength(200);
    }
}
