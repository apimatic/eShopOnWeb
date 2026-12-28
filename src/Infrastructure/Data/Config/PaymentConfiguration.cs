using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class OrderPaymentConfiguration : IEntityTypeConfiguration<OrderPayment>
{
    public void Configure(EntityTypeBuilder<OrderPayment> builder)
    {
        builder.HasIndex(p => p.OrderId).IsUnique();
        builder.HasIndex(p => p.BuyerId);
        builder.Property(p => p.BuyerId).IsRequired().HasMaxLength(256);
        builder.Property(p => p.State).IsRequired().HasMaxLength(32);
        builder.Property(p => p.Currency).IsRequired().HasMaxLength(3);
        builder.Property(p => p.Amount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.CapturedAmount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.PayPalFee).HasColumnType("decimal(18,2)");
        builder.Property(p => p.NetAmount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.Nonce).IsRequired().HasMaxLength(16);
        builder.Property(p => p.InvoiceId).HasMaxLength(127);
        builder.Property(p => p.PaymentMethodId).HasMaxLength(64);
        builder.Property(p => p.PayPalOrderId).HasMaxLength(64);
        builder.Property(p => p.AuthorizationId).HasMaxLength(64);
        builder.Property(p => p.AuthorizationStatus).HasMaxLength(32);
        builder.Property(p => p.CaptureId).HasMaxLength(64);
        builder.Property(p => p.CaptureStatus).HasMaxLength(32);
        builder.Property(p => p.LastError).HasMaxLength(1000);
        builder.HasMany(p => p.Refunds).WithOne().HasForeignKey(r => r.OrderPaymentId);
    }
}

public class PaymentRefundConfiguration : IEntityTypeConfiguration<PaymentRefund>
{
    public void Configure(EntityTypeBuilder<PaymentRefund> builder)
    {
        builder.HasIndex(r => new { r.OrderId, r.CallerKey }).IsUnique();
        builder.Property(r => r.CallerKey).IsRequired().HasMaxLength(128);
        builder.Property(r => r.PayPalRefundId).IsRequired().HasMaxLength(64);
        builder.Property(r => r.Status).HasMaxLength(32);
        builder.Property(r => r.Amount).HasColumnType("decimal(18,2)");
    }
}

public class PaymentMethodConfiguration : IEntityTypeConfiguration<PaymentMethod>
{
    public void Configure(EntityTypeBuilder<PaymentMethod> builder)
    {
        builder.HasIndex(p => p.PublicId).IsUnique();
        builder.HasIndex(p => p.BuyerId);
        builder.Property(p => p.PublicId).IsRequired().HasMaxLength(64);
        builder.Property(p => p.BuyerId).IsRequired().HasMaxLength(256);
        builder.Property(p => p.VaultId).IsRequired().HasMaxLength(64);
        builder.Property(p => p.PayPalCustomerId).HasMaxLength(64);
        builder.Property(p => p.MerchantCustomerId).IsRequired().HasMaxLength(64);
        builder.Property(p => p.Fingerprint).IsRequired().HasMaxLength(64);
        builder.Property(p => p.Brand).HasMaxLength(32);
        builder.Property(p => p.LastDigits).HasMaxLength(8);
        builder.Property(p => p.Expiry).HasMaxLength(8);
        builder.Property(p => p.HolderName).HasMaxLength(140);
    }
}
