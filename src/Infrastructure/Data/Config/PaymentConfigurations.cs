using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentRecordConfiguration : IEntityTypeConfiguration<PaymentRecord>
{
    public void Configure(EntityTypeBuilder<PaymentRecord> builder)
    {
        builder.Property(p => p.BuyerId).IsRequired().HasMaxLength(256);
        builder.Property(p => p.Currency).IsRequired().HasMaxLength(3);
        builder.Property(p => p.InvoiceId).IsRequired().HasMaxLength(127);
        builder.HasIndex(p => p.InvoiceId).IsUnique();
        builder.Property(p => p.Status).IsRequired().HasMaxLength(64);
        builder.Property(p => p.PayPalOrderId).HasMaxLength(64);
        builder.Property(p => p.AuthorizationId).HasMaxLength(64);
        builder.Property(p => p.AuthorizationStatus).HasMaxLength(64);
        builder.Property(p => p.CaptureId).HasMaxLength(64);
        builder.Property(p => p.CaptureStatus).HasMaxLength(64);
        builder.Property(p => p.CapturedAmount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.PayPalFee).HasColumnType("decimal(18,2)");
        builder.Property(p => p.NetAmount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.RefundedAmount).HasColumnType("decimal(18,2)");
        builder.HasIndex(p => p.OrderId).IsUnique();
        builder.HasIndex(p => p.PayPalOrderId);
        builder.HasIndex(p => p.AuthorizationId);
        builder.HasIndex(p => p.CaptureId);
    }
}

public class RefundRecordConfiguration : IEntityTypeConfiguration<RefundRecord>
{
    public void Configure(EntityTypeBuilder<RefundRecord> builder)
    {
        builder.Property(r => r.PayPalRefundId).IsRequired().HasMaxLength(64);
        builder.Property(r => r.IdempotencyKey).IsRequired().HasMaxLength(200);
        builder.Property(r => r.Currency).IsRequired().HasMaxLength(3);
        builder.Property(r => r.Status).IsRequired().HasMaxLength(64);
        builder.Property(r => r.Amount).HasColumnType("decimal(18,2)");
        builder.HasIndex(r => new { r.OrderId, r.IdempotencyKey }).IsUnique();
        builder.HasIndex(r => r.PayPalRefundId);
    }
}

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> builder)
    {
        builder.Property(s => s.BuyerId).IsRequired().HasMaxLength(256);
        builder.Property(s => s.PayPalPaymentTokenId).IsRequired().HasMaxLength(255);
        builder.Property(s => s.Brand).HasMaxLength(64);
        builder.Property(s => s.Last4).HasMaxLength(8);
        builder.Property(s => s.Expiry).HasMaxLength(7);
        builder.Property(s => s.CardholderName).HasMaxLength(300);
        builder.HasIndex(s => new { s.BuyerId, s.PayPalPaymentTokenId }).IsUnique();
        builder.HasIndex(s => s.PayPalPaymentTokenId);
    }
}

public class PaymentOperationClaimConfiguration : IEntityTypeConfiguration<PaymentOperationClaim>
{
    public void Configure(EntityTypeBuilder<PaymentOperationClaim> builder)
    {
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key).HasMaxLength(400);
        builder.Property(c => c.OperationType).IsRequired().HasMaxLength(64);
        builder.Property(c => c.Status).IsRequired().HasMaxLength(64);
        builder.Property(c => c.Message).HasMaxLength(1000);
    }
}
