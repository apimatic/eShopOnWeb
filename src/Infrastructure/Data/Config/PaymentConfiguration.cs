using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class OrderPaymentConfiguration : IEntityTypeConfiguration<OrderPayment>
{
    public void Configure(EntityTypeBuilder<OrderPayment> builder)
    {
        builder.Property(p => p.OrderId).IsRequired();
        builder.Property(p => p.MerchantReference).HasMaxLength(127);
        builder.HasIndex(p => p.OrderId).IsUnique();
        builder.Property(p => p.Currency).IsRequired().HasMaxLength(10);
        builder.Property(p => p.CapturedAmount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.PaypalFee).HasColumnType("decimal(18,2)");
        builder.Property(p => p.NetAmount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.RefundedAmount).HasColumnType("decimal(18,2)");
        builder.HasMany(p => p.Refunds).WithOne().HasForeignKey(r => r.OrderPaymentId).OnDelete(DeleteBehavior.Cascade);
    }
}

public class PaymentRefundConfiguration : IEntityTypeConfiguration<PaymentRefund>
{
    public void Configure(EntityTypeBuilder<PaymentRefund> builder)
    {
        builder.Property(r => r.OrderId).IsRequired();
        builder.Property(r => r.IdempotencyKey).IsRequired().HasMaxLength(200);
        builder.Property(r => r.Amount).HasColumnType("decimal(18,2)");
        builder.Property(r => r.PaypalFee).HasColumnType("decimal(18,2)");
        builder.Property(r => r.NetAmount).HasColumnType("decimal(18,2)");
        builder.Property(r => r.Currency).HasMaxLength(10);
        builder.HasIndex(r => new { r.OrderId, r.IdempotencyKey }).IsUnique();
    }
}

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> builder)
    {
        builder.Property(m => m.ShopperId).IsRequired().HasMaxLength(256);
        builder.Property(m => m.PayPalPaymentTokenId).IsRequired().HasMaxLength(256);
        builder.Property(m => m.Brand).HasMaxLength(64);
        builder.Property(m => m.Last4).HasMaxLength(4);
        builder.Property(m => m.Expiry).HasMaxLength(16);
        builder.Property(m => m.CardholderName).HasMaxLength(300);
        builder.HasIndex(m => new { m.ShopperId, m.PayPalPaymentTokenId });
    }
}
