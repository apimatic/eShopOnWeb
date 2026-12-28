using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PayPalPaymentConfiguration : IEntityTypeConfiguration<PayPalPayment>
{
    public void Configure(EntityTypeBuilder<PayPalPayment> b)
    {
        b.HasIndex(p => p.OrderId).IsUnique();
        b.Property(p => p.State).HasMaxLength(40).IsRequired();
        b.Property(p => p.Currency).HasMaxLength(3).IsRequired();
        b.Property(p => p.Total).HasColumnType("decimal(18,2)");
        b.Property(p => p.CapturedAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.PayPalFee).HasColumnType("decimal(18,2)");
        b.Property(p => p.NetAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.PayPalOrderId).HasMaxLength(64);
        b.Property(p => p.PayPalOrderStatus).HasMaxLength(40);
        b.Property(p => p.AuthorizationId).HasMaxLength(64);
        b.Property(p => p.AuthorizationStatus).HasMaxLength(40);
        b.Property(p => p.AuthorizationCreated).HasMaxLength(40);
        b.Property(p => p.AuthorizationExpires).HasMaxLength(40);
        b.Property(p => p.CardBrand).HasMaxLength(30);
        b.Property(p => p.CardLast4).HasMaxLength(4);
        b.Property(p => p.CaptureId).HasMaxLength(64);
        b.Property(p => p.CaptureStatus).HasMaxLength(40);
        b.Property(p => p.LastError).HasMaxLength(500);
        b.Property(p => p.RowVersion).IsRowVersion();
        b.HasMany(p => p.Refunds).WithOne().HasForeignKey(r => r.PayPalPaymentId);
        b.Navigation(p => p.Refunds).AutoInclude(false);
    }
}

public class PayPalRefundConfiguration : IEntityTypeConfiguration<PayPalRefund>
{
    public void Configure(EntityTypeBuilder<PayPalRefund> b)
    {
        b.HasIndex(r => new { r.OrderId, r.IdempotencyKey }).IsUnique();
        b.Property(r => r.IdempotencyKey).HasMaxLength(128).IsRequired();
        b.Property(r => r.Amount).HasColumnType("decimal(18,2)");
        b.Property(r => r.PayPalRefundId).HasMaxLength(64);
        b.Property(r => r.Status).HasMaxLength(40);
    }
}

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> b)
    {
        b.HasIndex(s => s.VaultId).IsUnique();
        b.HasIndex(s => s.ShopperId);
        b.Property(s => s.ShopperId).HasMaxLength(256).IsRequired();
        b.Property(s => s.VaultId).HasMaxLength(64).IsRequired();
        b.Property(s => s.Brand).HasMaxLength(30);
        b.Property(s => s.Last4).HasMaxLength(4);
        b.Property(s => s.Expiry).HasMaxLength(10);
    }
}
