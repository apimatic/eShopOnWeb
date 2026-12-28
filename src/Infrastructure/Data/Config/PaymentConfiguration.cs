using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentConfiguration : IEntityTypeConfiguration<Payment>
{
    public void Configure(EntityTypeBuilder<Payment> b)
    {
        b.HasIndex(p => p.OrderId).IsUnique();
        b.HasIndex(p => p.OwnerId);
        b.Property(p => p.OwnerId).IsRequired().HasMaxLength(256);
        b.Property(p => p.Currency).IsRequired().HasMaxLength(3);
        b.Property(p => p.Amount).HasColumnType("decimal(18,2)");
        b.Property(p => p.CapturedAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.PayPalFee).HasColumnType("decimal(18,2)");
        b.Property(p => p.NetAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.RefundedAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.PayPalOrderId).HasMaxLength(64);
        b.Property(p => p.AuthorizationId).HasMaxLength(64);
        b.Property(p => p.AuthorizationStatus).HasMaxLength(64);
        b.Property(p => p.CaptureId).HasMaxLength(64);
        b.Property(p => p.CaptureStatus).HasMaxLength(64);
        b.Property(p => p.CardBrand).HasMaxLength(32);
        b.Property(p => p.CardLast4).HasMaxLength(4);
        b.HasMany(p => p.Refunds).WithOne().HasForeignKey(r => r.PaymentId);
    }
}

public class PaymentRefundConfiguration : IEntityTypeConfiguration<PaymentRefund>
{
    public void Configure(EntityTypeBuilder<PaymentRefund> b)
    {
        b.HasIndex(r => new { r.PaymentId, r.IdempotencyKey }).IsUnique();
        b.Property(r => r.IdempotencyKey).IsRequired().HasMaxLength(128);
        b.Property(r => r.PayPalRefundId).HasMaxLength(64);
        b.Property(r => r.Status).HasMaxLength(64);
        b.Property(r => r.Amount).HasColumnType("decimal(18,2)");
    }
}

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> b)
    {
        b.HasIndex(s => s.PaymentMethodId).IsUnique();
        b.HasIndex(s => s.OwnerId);
        b.Property(s => s.PaymentMethodId).IsRequired().HasMaxLength(64);
        b.Property(s => s.OwnerId).IsRequired().HasMaxLength(256);
        b.Property(s => s.PayPalTokenId).IsRequired().HasMaxLength(64);
        b.Property(s => s.Brand).HasMaxLength(32);
        b.Property(s => s.Last4).IsRequired().HasMaxLength(4);
        b.Property(s => s.Expiry).HasMaxLength(7);
    }
}
