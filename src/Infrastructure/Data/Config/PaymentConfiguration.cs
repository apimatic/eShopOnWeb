using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class OrderPaymentConfiguration : IEntityTypeConfiguration<OrderPayment>
{
    public void Configure(EntityTypeBuilder<OrderPayment> builder)
    {
        builder.Ignore(p => p.InvoiceId);
        builder.Property(p => p.BuyerId).IsRequired().HasMaxLength(256);
        builder.Property(p => p.Status).IsRequired().HasMaxLength(40);
        builder.Property(p => p.Currency).IsRequired().HasMaxLength(3);
        builder.Property(p => p.PayPalOrderId).HasMaxLength(64);
        builder.Property(p => p.PayPalOrderStatus).HasMaxLength(40);
        builder.Property(p => p.AuthorizationId).HasMaxLength(64);
        builder.Property(p => p.AuthorizationStatus).HasMaxLength(40);
        builder.Property(p => p.CaptureId).HasMaxLength(64);
        builder.Property(p => p.CaptureStatus).HasMaxLength(40);
        builder.Property(p => p.LastErrorCode).HasMaxLength(100);
        builder.Property(p => p.LastErrorDebugId).HasMaxLength(100);
        builder.Property(p => p.Version).IsConcurrencyToken();
        builder.Property(p => p.Nonce).IsRequired().HasMaxLength(12);
        builder.HasIndex(p => p.OrderId).IsUnique();
        builder.HasIndex(p => p.BuyerId);
        builder.HasIndex(p => p.CaptureId);
        builder.HasOne<Order>().WithOne().HasForeignKey<OrderPayment>(p => p.OrderId);
    }
}

public class PaymentRefundConfiguration : IEntityTypeConfiguration<PaymentRefund>
{
    public void Configure(EntityTypeBuilder<PaymentRefund> builder)
    {
        builder.Property(r => r.KeyHash).IsRequired().HasMaxLength(64);
        builder.Property(r => r.CaptureId).IsRequired().HasMaxLength(64);
        builder.Property(r => r.Currency).IsRequired().HasMaxLength(3);
        builder.Property(r => r.State).IsRequired().HasMaxLength(20);
        builder.Property(r => r.PayPalRefundId).HasMaxLength(64);
        builder.Property(r => r.PayPalStatus).HasMaxLength(40);
        builder.Property(r => r.CustomId).IsRequired().HasMaxLength(127);
        builder.HasIndex(r => new { r.OrderId, r.KeyHash }).IsUnique();
        builder.HasIndex(r => r.PayPalRefundId);
    }
}

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> builder)
    {
        builder.Property(s => s.BuyerId).IsRequired().HasMaxLength(256);
        builder.Property(s => s.PayPalTokenId).IsRequired().HasMaxLength(64);
        builder.Property(s => s.PayPalCustomerId).HasMaxLength(64);
        builder.Property(s => s.Brand).HasMaxLength(40);
        builder.Property(s => s.LastDigits).HasMaxLength(8);
        builder.Property(s => s.Expiry).HasMaxLength(10);
        builder.Property(s => s.State).IsRequired().HasMaxLength(20);
        builder.HasIndex(s => s.PublicId).IsUnique();
        builder.HasIndex(s => s.BuyerId);
    }
}
