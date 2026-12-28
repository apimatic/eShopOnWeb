using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class OrderPaymentConfiguration : IEntityTypeConfiguration<OrderPayment>
{
    public void Configure(EntityTypeBuilder<OrderPayment> b)
    {
        b.HasIndex(p => p.OrderId).IsUnique();
        b.HasIndex(p => p.BuyerId);
        b.Property(p => p.BuyerId).IsRequired().HasMaxLength(256);
        b.Property(p => p.State).IsRequired().HasMaxLength(32);
        b.Property(p => p.Currency).IsRequired().HasMaxLength(3);
        b.Property(p => p.PayPalOrderId).HasMaxLength(64);
        b.Property(p => p.AuthorizationId).HasMaxLength(64);
        b.Property(p => p.AuthorizationStatus).HasMaxLength(32);
        b.Property(p => p.CaptureId).HasMaxLength(64);
        b.Property(p => p.CaptureStatus).HasMaxLength(32);
        b.Property(p => p.CardBrand).HasMaxLength(32);
        b.Property(p => p.CardLast4).HasMaxLength(4);
        b.Property(p => p.LastError).HasMaxLength(512);
        b.Property(p => p.OrderTotal).HasColumnType("decimal(18,2)");
        b.Property(p => p.AuthorizedAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.CapturedAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.PayPalFee).HasColumnType("decimal(18,2)");
        b.Property(p => p.NetAmount).HasColumnType("decimal(18,2)");
    }
}

public class OrderRefundConfiguration : IEntityTypeConfiguration<OrderRefund>
{
    public void Configure(EntityTypeBuilder<OrderRefund> b)
    {
        b.HasIndex(r => new { r.OrderId, r.CallerKey }).IsUnique();
        b.Property(r => r.CallerKey).IsRequired().HasMaxLength(128);
        b.Property(r => r.PayPalRefundId).IsRequired().HasMaxLength(64);
        b.Property(r => r.Status).IsRequired().HasMaxLength(32);
        b.Property(r => r.Amount).HasColumnType("decimal(18,2)");
    }
}

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> b)
    {
        b.HasIndex(s => s.ShopperId);
        b.HasIndex(s => s.PayPalTokenId).IsUnique();
        b.Property(s => s.ShopperId).IsRequired().HasMaxLength(256);
        b.Property(s => s.PayPalTokenId).IsRequired().HasMaxLength(64);
        b.Property(s => s.PayPalCustomerId).IsRequired().HasMaxLength(64);
        b.Property(s => s.Brand).HasMaxLength(32);
        b.Property(s => s.Last4).HasMaxLength(4);
        b.Property(s => s.Expiry).HasMaxLength(7);
        b.Property(s => s.SaveKey).HasMaxLength(128);
    }
}
