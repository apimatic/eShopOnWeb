using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentConfiguration : IEntityTypeConfiguration<Payment>
{
    public void Configure(EntityTypeBuilder<Payment> b)
    {
        b.HasIndex(p => p.OrderId).IsUnique();
        b.Property(p => p.BuyerId).IsRequired().HasMaxLength(256);
        b.Property(p => p.Reference).IsRequired().HasMaxLength(32);
        b.Property(p => p.Currency).IsRequired().HasMaxLength(8);
        foreach (var n in new[] { nameof(Payment.PayPalOrderId), nameof(Payment.PayPalOrderStatus), nameof(Payment.AuthorizationId),
                     nameof(Payment.AuthorizationStatus), nameof(Payment.CaptureId), nameof(Payment.CaptureStatus) })
            b.Property(n).HasMaxLength(64);
        b.Property(p => p.CardDescription).HasMaxLength(100);
        foreach (var n in new[] { nameof(Payment.ExpectedAmount), nameof(Payment.AuthorizedAmount), nameof(Payment.CapturedAmount),
                     nameof(Payment.PayPalFee), nameof(Payment.NetAmount) })
            b.Property(n).HasColumnType("decimal(18,2)");
        b.HasMany(p => p.Refunds).WithOne().HasForeignKey(r => r.PaymentId).OnDelete(DeleteBehavior.Cascade);
    }
}

public class PaymentRefundConfiguration : IEntityTypeConfiguration<PaymentRefund>
{
    public void Configure(EntityTypeBuilder<PaymentRefund> b)
    {
        b.HasIndex(r => new { r.PaymentId, r.CallerKey }).IsUnique();
        b.Property(r => r.CallerKey).IsRequired().HasMaxLength(64);
        b.Property(r => r.PayPalRefundId).IsRequired().HasMaxLength(64);
        b.Property(r => r.Status).HasMaxLength(32);
        b.Property(r => r.Amount).HasColumnType("decimal(18,2)");
    }
}

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> b)
    {
        b.HasIndex(m => new { m.OwnerId, m.PayPalTokenId }).IsUnique();
        b.Property(m => m.OwnerId).IsRequired().HasMaxLength(256);
        b.Property(m => m.PayPalTokenId).IsRequired().HasMaxLength(64);
        b.Property(m => m.CustomerId).IsRequired().HasMaxLength(64);
        b.Property(m => m.Brand).HasMaxLength(32);
        b.Property(m => m.LastDigits).HasMaxLength(8);
        b.Property(m => m.Expiry).HasMaxLength(16);
    }
}
