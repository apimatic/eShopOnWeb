using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class OrderPaymentConfiguration : IEntityTypeConfiguration<OrderPayment>
{
    public void Configure(EntityTypeBuilder<OrderPayment> b)
    {
        b.HasIndex(p => p.OrderId).IsUnique();
        b.Property(p => p.InvoiceId).HasMaxLength(64).IsRequired();
        b.Property(p => p.State).HasMaxLength(32).IsRequired();
        b.Property(p => p.Currency).HasMaxLength(8);
        foreach (var name in new[] { nameof(OrderPayment.OrderTotal), nameof(OrderPayment.AuthorizedAmount),
                     nameof(OrderPayment.CapturedAmount), nameof(OrderPayment.PayPalFee), nameof(OrderPayment.NetAmount) })
            b.Property(name).HasColumnType("decimal(18,2)");
        b.Property(p => p.PayPalOrderId).HasMaxLength(64);
        b.Property(p => p.AuthorizationId).HasMaxLength(64);
        b.Property(p => p.AuthorizationStatus).HasMaxLength(32);
        b.Property(p => p.CaptureId).HasMaxLength(64);
        b.Property(p => p.CaptureStatus).HasMaxLength(32);
    }
}

public class PaymentRefundConfiguration : IEntityTypeConfiguration<PaymentRefund>
{
    public void Configure(EntityTypeBuilder<PaymentRefund> b)
    {
        b.HasIndex(r => new { r.OrderId, r.IdempotencyKey }).IsUnique();
        b.Property(r => r.IdempotencyKey).HasMaxLength(128).IsRequired();
        b.Property(r => r.RefundId).HasMaxLength(64);
        b.Property(r => r.Status).HasMaxLength(32);
        b.Property(r => r.Amount).HasColumnType("decimal(18,2)");
    }
}

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> b)
    {
        b.HasIndex(m => m.OwnerId);
        b.HasIndex(m => new { m.OwnerId, m.ClientRequestId }).IsUnique();
        b.Property(m => m.OwnerId).HasMaxLength(256).IsRequired();
        b.Property(m => m.PayPalTokenId).HasMaxLength(64).IsRequired();
        b.Property(m => m.ClientRequestId).HasMaxLength(128);
        b.Property(m => m.Brand).HasMaxLength(32);
        b.Property(m => m.LastDigits).HasMaxLength(8);
        b.Property(m => m.Expiry).HasMaxLength(8);
    }
}
