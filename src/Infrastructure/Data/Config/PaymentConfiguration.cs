using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentConfiguration : IEntityTypeConfiguration<Payment>
{
    public void Configure(EntityTypeBuilder<Payment> b)
    {
        b.HasOne(p => p.Order).WithOne().HasForeignKey<Payment>(p => p.OrderId).OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(p => p.OrderId).IsUnique();
        b.HasIndex(p => p.BuyerId);
        b.Property(p => p.BuyerId).IsRequired().HasMaxLength(256);
        b.Property(p => p.Currency).IsRequired().HasMaxLength(3);
        b.Property(p => p.State).HasConversion<string>().HasMaxLength(32);
        b.Property(p => p.LastError).HasMaxLength(500);
        b.Property(p => p.CardBrand).HasMaxLength(32);
        b.Property(p => p.CardLast4).HasMaxLength(4);
        b.Property(p => p.PayPalOrderId).HasMaxLength(64);
        b.Property(p => p.PayPalOrderStatus).HasMaxLength(32);
        b.Property(p => p.AuthorizationId).HasMaxLength(64);
        b.Property(p => p.AuthorizationStatus).HasMaxLength(32);
        b.Property(p => p.CaptureId).HasMaxLength(64);
        b.Property(p => p.CaptureStatus).HasMaxLength(32);
        foreach (var n in new[] { nameof(Payment.Amount), nameof(Payment.AuthorizedAmount), nameof(Payment.CapturedAmount), nameof(Payment.PayPalFee), nameof(Payment.NetAmount) })
            b.Property(n).HasColumnType("decimal(18,2)");
        b.Ignore(p => p.RefundedAmount);
        b.HasMany(p => p.Refunds).WithOne().HasForeignKey(r => r.PaymentId).OnDelete(DeleteBehavior.Cascade);
        b.Navigation(p => p.Refunds).AutoInclude(false);
    }
}

public class PaymentRefundConfiguration : IEntityTypeConfiguration<PaymentRefund>
{
    public void Configure(EntityTypeBuilder<PaymentRefund> b)
    {
        b.HasIndex(r => new { r.PaymentId, r.CallerKey }).IsUnique();
        b.Property(r => r.CallerKey).IsRequired().HasMaxLength(128);
        b.Property(r => r.Amount).HasColumnType("decimal(18,2)");
        b.Property(r => r.PayPalFee).HasColumnType("decimal(18,2)");
        b.Property(r => r.NetAmount).HasColumnType("decimal(18,2)");
        b.Property(r => r.RefundId).HasMaxLength(64);
        b.Property(r => r.Status).HasMaxLength(32);
        b.Property(r => r.Note).HasMaxLength(255);
    }
}

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> b)
    {
        b.HasIndex(s => s.OwnerId);
        b.HasIndex(s => new { s.OwnerId, s.PayPalTokenId }).IsUnique();
        b.Property(s => s.OwnerId).IsRequired().HasMaxLength(256);
        b.Property(s => s.PayPalTokenId).IsRequired().HasMaxLength(64);
        b.Property(s => s.Brand).HasMaxLength(32);
        b.Property(s => s.Last4).HasMaxLength(4);
    }
}
