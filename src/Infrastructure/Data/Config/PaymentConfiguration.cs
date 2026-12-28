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
        b.Property(p => p.State).IsRequired().HasMaxLength(32);
        b.Property(p => p.Reference).IsRequired().HasMaxLength(16);
        b.Property(p => p.Currency).IsRequired().HasMaxLength(3);
        b.Property(p => p.Amount).HasColumnType("decimal(18,2)");
        b.Property(p => p.CapturedAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.PayPalFee).HasColumnType("decimal(18,2)");
        b.Property(p => p.NetAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.RefundedAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.PayPalOrderId).HasMaxLength(64);
        b.Property(p => p.PayPalOrderStatus).HasMaxLength(32);
        b.Property(p => p.AuthorizationId).HasMaxLength(64);
        b.Property(p => p.AuthorizationStatus).HasMaxLength(32);
        b.Property(p => p.CaptureId).HasMaxLength(64);
        b.Property(p => p.CaptureStatus).HasMaxLength(32);
        b.Property(p => p.PaymentMethodId).HasMaxLength(64);
        b.Property(p => p.CardBrand).HasMaxLength(32);
        b.Property(p => p.CardLast4).HasMaxLength(4);
    }
}

public class PaymentRefundConfiguration : IEntityTypeConfiguration<PaymentRefund>
{
    public void Configure(EntityTypeBuilder<PaymentRefund> b)
    {
        b.HasIndex(r => new { r.OrderId, r.CallerKey }).IsUnique();
        b.Property(r => r.CallerKey).IsRequired().HasMaxLength(128);
        b.Property(r => r.PayPalRefundId).HasMaxLength(64);
        b.Property(r => r.Status).HasMaxLength(32);
        b.Property(r => r.Currency).IsRequired().HasMaxLength(3);
        b.Property(r => r.Amount).HasColumnType("decimal(18,2)");
    }
}

public class PaymentMethodConfiguration : IEntityTypeConfiguration<PaymentMethod>
{
    public void Configure(EntityTypeBuilder<PaymentMethod> b)
    {
        b.HasKey(m => m.Id);
        b.Property(m => m.Id).HasMaxLength(64);
        b.HasIndex(m => m.BuyerId);
        b.Property(m => m.BuyerId).IsRequired().HasMaxLength(256);
        b.Property(m => m.VaultTokenId).IsRequired().HasMaxLength(64);
        b.Property(m => m.Brand).HasMaxLength(32);
        b.Property(m => m.Last4).HasMaxLength(4);
        b.Property(m => m.Expiry).HasMaxLength(8);
    }
}
