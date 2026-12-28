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
        b.Property(p => p.Reference).IsRequired().HasMaxLength(32);
        b.Property(p => p.Currency).IsRequired().HasMaxLength(3);
        b.Property(p => p.Amount).HasColumnType("decimal(18,2)");
        b.Property(p => p.CapturedAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.PayPalFee).HasColumnType("decimal(18,2)");
        b.Property(p => p.NetAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.PaymentMethodId).HasMaxLength(64);
        b.Property(p => p.PayPalOrderId).HasMaxLength(64);
        b.Property(p => p.AuthorizationId).HasMaxLength(64);
        b.Property(p => p.AuthorizationStatus).HasMaxLength(32);
        b.Property(p => p.CaptureId).HasMaxLength(64);
        b.Property(p => p.CaptureStatus).HasMaxLength(32);
        b.Property(p => p.CardBrand).HasMaxLength(32);
        b.Property(p => p.CardLastDigits).HasMaxLength(8);
        b.HasMany(p => p.Refunds).WithOne().HasForeignKey(r => r.PaymentId);
    }
}

public class PaymentRefundConfiguration : IEntityTypeConfiguration<PaymentRefund>
{
    public void Configure(EntityTypeBuilder<PaymentRefund> b)
    {
        b.HasIndex(r => new { r.PaymentId, r.KeyDigest }).IsUnique();
        b.Property(r => r.KeyDigest).IsRequired().HasMaxLength(64);
        b.Property(r => r.RefundId).HasMaxLength(64);
        b.Property(r => r.Status).HasMaxLength(32);
        b.Property(r => r.Amount).HasColumnType("decimal(18,2)");
    }
}

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> b)
    {
        b.HasIndex(m => m.PublicId).IsUnique();
        b.HasIndex(m => new { m.BuyerId, m.FingerprintDigest }).IsUnique();
        b.Property(m => m.PublicId).IsRequired().HasMaxLength(64);
        b.Property(m => m.BuyerId).IsRequired().HasMaxLength(256);
        b.Property(m => m.VaultId).IsRequired().HasMaxLength(64);
        b.Property(m => m.FingerprintDigest).IsRequired().HasMaxLength(64);
        b.Property(m => m.Brand).HasMaxLength(32);
        b.Property(m => m.LastDigits).HasMaxLength(8);
        b.Property(m => m.Expiry).HasMaxLength(8);
        b.Property(m => m.NameOnCard).HasMaxLength(140);
    }
}

public class PayPalCustomerConfiguration : IEntityTypeConfiguration<PayPalCustomer>
{
    public void Configure(EntityTypeBuilder<PayPalCustomer> b)
    {
        b.HasIndex(c => c.BuyerId).IsUnique();
        b.Property(c => c.BuyerId).IsRequired().HasMaxLength(256);
        b.Property(c => c.MerchantCustomerId).IsRequired().HasMaxLength(64);
        b.Property(c => c.PayPalCustomerId).HasMaxLength(64);
    }
}
