using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentConfiguration : IEntityTypeConfiguration<Payment>
{
    public void Configure(EntityTypeBuilder<Payment> builder)
    {
        builder.HasIndex(p => p.OrderId).IsUnique();
        builder.HasIndex(p => new { p.BuyerId, p.OrderKey }).IsUnique().HasFilter("[OrderKey] IS NOT NULL");
        builder.Property(p => p.BuyerId).IsRequired().HasMaxLength(256);
        builder.Property(p => p.OrderKey).HasMaxLength(128);
        builder.Property(p => p.Currency).IsRequired().HasMaxLength(3);
        builder.Property(p => p.State).IsRequired().HasMaxLength(32);
        builder.Property(p => p.PayPalOrderId).HasMaxLength(64);
        builder.Property(p => p.PayPalOrderStatus).HasMaxLength(64);
        builder.Property(p => p.AuthorizationId).HasMaxLength(64);
        builder.Property(p => p.AuthorizationStatus).HasMaxLength(64);
        builder.Property(p => p.CaptureId).HasMaxLength(64);
        builder.Property(p => p.CaptureStatus).HasMaxLength(64);
        builder.Property(p => p.VoidStatus).HasMaxLength(64);
        builder.Property(p => p.Amount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.CapturedAmount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.PayPalFee).HasColumnType("decimal(18,2)");
        builder.Property(p => p.NetAmount).HasColumnType("decimal(18,2)");
        builder.Ignore(p => p.RefundedAmount);
        builder.HasMany(p => p.Refunds).WithOne().HasForeignKey(r => r.PaymentId);
    }
}

public class PaymentRefundConfiguration : IEntityTypeConfiguration<PaymentRefund>
{
    public void Configure(EntityTypeBuilder<PaymentRefund> builder)
    {
        builder.HasIndex(r => new { r.PaymentId, r.CallerKey }).IsUnique();
        builder.Property(r => r.CallerKey).IsRequired().HasMaxLength(128);
        builder.Property(r => r.PayPalRequestId).IsRequired().HasMaxLength(108);
        builder.Property(r => r.PayPalRefundId).IsRequired().HasMaxLength(64);
        builder.Property(r => r.Status).IsRequired().HasMaxLength(32);
        builder.Property(r => r.Amount).HasColumnType("decimal(18,2)");
    }
}

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> builder)
    {
        builder.HasIndex(s => s.PayPalTokenId).IsUnique();
        builder.HasIndex(s => s.BuyerId);
        builder.Property(s => s.BuyerId).IsRequired().HasMaxLength(256);
        builder.Property(s => s.PayPalTokenId).IsRequired().HasMaxLength(64);
        builder.Property(s => s.PayPalCustomerId).HasMaxLength(64);
        builder.Property(s => s.Brand).IsRequired().HasMaxLength(32);
        builder.Property(s => s.Last4).IsRequired().HasMaxLength(4);
        builder.Property(s => s.Expiry).HasMaxLength(7);
    }
}
