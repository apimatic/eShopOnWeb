using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class OrderPaymentConfiguration : IEntityTypeConfiguration<OrderPayment>
{
    public void Configure(EntityTypeBuilder<OrderPayment> b)
    {
        b.HasIndex(p => p.OrderId).IsUnique();
        b.Property(p => p.BuyerId).IsRequired().HasMaxLength(256);
        b.Property(p => p.State).IsRequired().HasMaxLength(40);
        b.Property(p => p.InvoiceBase).HasMaxLength(40);
        b.Property(p => p.Total).HasColumnType("decimal(18,2)");
        b.Property(p => p.CapturedAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.PayPalFee).HasColumnType("decimal(18,2)");
        b.Property(p => p.NetAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.RefundedTotal).HasColumnType("decimal(18,2)");
        b.Property(p => p.Currency).HasMaxLength(3);
        b.Property(p => p.FailureReason).HasMaxLength(500);
    }
}

public class PaymentRefundConfiguration : IEntityTypeConfiguration<PaymentRefund>
{
    public void Configure(EntityTypeBuilder<PaymentRefund> b)
    {
        b.HasIndex(r => new { r.OrderId, r.KeyHash }).IsUnique();
        b.Property(r => r.KeyHash).HasMaxLength(64);
        b.Property(r => r.PayPalRequestId).HasMaxLength(120);
        b.Property(r => r.RefundId).HasMaxLength(64);
        b.Property(r => r.Amount).HasColumnType("decimal(18,2)");
    }
}

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> b)
    {
        b.HasIndex(m => new { m.BuyerId, m.PayPalTokenId }).IsUnique();
        b.Property(m => m.BuyerId).IsRequired().HasMaxLength(256);
        b.Property(m => m.PayPalTokenId).IsRequired().HasMaxLength(64);
    }
}

public class ShopperVaultProfileConfiguration : IEntityTypeConfiguration<ShopperVaultProfile>
{
    public void Configure(EntityTypeBuilder<ShopperVaultProfile> b)
    {
        b.HasIndex(p => p.BuyerId).IsUnique();
        b.Property(p => p.BuyerId).IsRequired().HasMaxLength(256);
        b.Property(p => p.PayPalCustomerId).HasMaxLength(64);
    }
}
