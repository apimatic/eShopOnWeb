using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentRecordConfiguration : IEntityTypeConfiguration<PaymentRecord>
{
    public void Configure(EntityTypeBuilder<PaymentRecord> b)
    {
        b.HasIndex(p => p.OrderId).IsUnique();
        b.HasOne(p => p.Order).WithMany().HasForeignKey(p => p.OrderId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(p => p.BuyerId);
        b.Property(p => p.BuyerId).IsRequired().HasMaxLength(256);
        b.Property(p => p.Currency).IsRequired().HasMaxLength(3);
        b.Property(p => p.State).IsRequired().HasMaxLength(32);
        b.Property(p => p.KeyNonce).IsRequired().HasMaxLength(16);
        b.Property(p => p.LastError).HasMaxLength(1000);
        b.Property(p => p.PayPalOrderId).HasMaxLength(64);
        b.Property(p => p.AuthorizationId).HasMaxLength(64);
        b.Property(p => p.AuthorizationStatus).HasMaxLength(32);
        b.Property(p => p.CaptureId).HasMaxLength(64);
        b.Property(p => p.CaptureStatus).HasMaxLength(32);
        b.Property(p => p.Amount).HasColumnType("decimal(18,2)");
        b.Property(p => p.AuthorizedAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.CapturedAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.PayPalFee).HasColumnType("decimal(18,2)");
        b.Property(p => p.NetAmount).HasColumnType("decimal(18,2)");
        b.HasMany(p => p.Refunds).WithOne().HasForeignKey(r => r.PaymentRecordId);
    }
}

public class PaymentRefundConfiguration : IEntityTypeConfiguration<PaymentRefund>
{
    public void Configure(EntityTypeBuilder<PaymentRefund> b)
    {
        b.HasIndex(r => new { r.OrderId, r.IdempotencyKey }).IsUnique();
        b.Property(r => r.IdempotencyKey).IsRequired().HasMaxLength(128);
        b.Property(r => r.RefundId).IsRequired().HasMaxLength(64);
        b.Property(r => r.Status).IsRequired().HasMaxLength(32);
        b.Property(r => r.Currency).IsRequired().HasMaxLength(3);
        b.Property(r => r.Amount).HasColumnType("decimal(18,2)");
    }
}

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> b)
    {
        b.HasIndex(s => s.PayPalTokenId).IsUnique();
        b.HasIndex(s => s.BuyerId);
        b.Property(s => s.BuyerId).IsRequired().HasMaxLength(256);
        b.Property(s => s.PayPalTokenId).IsRequired().HasMaxLength(64);
        b.Property(s => s.Brand).IsRequired().HasMaxLength(32);
        b.Property(s => s.Last4).IsRequired().HasMaxLength(4);
        b.Property(s => s.Expiry).HasMaxLength(7);
        b.Property(s => s.CardholderName).HasMaxLength(128);
    }
}

public class ShopperVaultCustomerConfiguration : IEntityTypeConfiguration<ShopperVaultCustomer>
{
    public void Configure(EntityTypeBuilder<ShopperVaultCustomer> b)
    {
        b.HasIndex(s => s.BuyerId).IsUnique();
        b.Property(s => s.BuyerId).IsRequired().HasMaxLength(256);
        b.Property(s => s.MerchantCustomerId).IsRequired().HasMaxLength(64);
        b.Property(s => s.KeyNonce).IsRequired().HasMaxLength(16);
        b.Property(s => s.PayPalCustomerId).HasMaxLength(64);
    }
}
