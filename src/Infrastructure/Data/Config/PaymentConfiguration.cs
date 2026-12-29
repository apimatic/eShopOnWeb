using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class OrderPaymentConfiguration : IEntityTypeConfiguration<OrderPayment>
{
    public void Configure(EntityTypeBuilder<OrderPayment> builder)
    {
        builder.HasIndex(p => p.OrderId).IsUnique();
        builder.Property(p => p.RequestSalt).IsRequired().HasMaxLength(32);
        builder.Property(p => p.BuyerId).IsRequired().HasMaxLength(256);
        builder.Property(p => p.Status).IsRequired().HasMaxLength(40);
        builder.Property(p => p.Currency).IsRequired().HasMaxLength(3);
        builder.Property(p => p.Amount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.CapturedAmount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.PayPalFee).HasColumnType("decimal(18,2)");
        builder.Property(p => p.NetAmount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.PayPalOrderId).HasMaxLength(64);
        builder.Property(p => p.PayPalOrderStatus).HasMaxLength(40);
        builder.Property(p => p.CardBrand).HasMaxLength(40);
        builder.Property(p => p.CardLastDigits).HasMaxLength(8);
        builder.Property(p => p.AuthorizationId).HasMaxLength(64);
        builder.Property(p => p.AuthorizationStatus).HasMaxLength(40);
        builder.Property(p => p.CaptureId).HasMaxLength(64);
        builder.Property(p => p.CaptureStatus).HasMaxLength(40);
        builder.Property(p => p.LastError).HasMaxLength(500);
        builder.HasIndex(p => p.BuyerId);
        builder.HasMany(p => p.Refunds).WithOne().HasForeignKey(r => r.OrderPaymentId);
    }
}

public class OrderRefundConfiguration : IEntityTypeConfiguration<OrderRefund>
{
    public void Configure(EntityTypeBuilder<OrderRefund> builder)
    {
        builder.HasIndex(r => new { r.OrderId, r.CallerKey }).IsUnique();
        builder.Property(r => r.CallerKey).IsRequired().HasMaxLength(128);
        builder.Property(r => r.Amount).HasColumnType("decimal(18,2)");
        builder.Property(r => r.PayPalFeeRefunded).HasColumnType("decimal(18,2)");
        builder.Property(r => r.NetRefunded).HasColumnType("decimal(18,2)");
        builder.Property(r => r.Currency).IsRequired().HasMaxLength(3);
        builder.Property(r => r.Status).IsRequired().HasMaxLength(20);
        builder.Property(r => r.PayPalRefundId).HasMaxLength(64);
    }
}

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> builder)
    {
        builder.HasIndex(s => s.OwnerId);
        builder.Property(s => s.OwnerId).IsRequired().HasMaxLength(256);
        builder.Property(s => s.VaultId).IsRequired().HasMaxLength(64);
        builder.Property(s => s.Brand).HasMaxLength(40);
        builder.Property(s => s.LastDigits).HasMaxLength(8);
        builder.Property(s => s.Expiry).HasMaxLength(10);
        builder.Property(s => s.CardholderName).HasMaxLength(100);
    }
}
