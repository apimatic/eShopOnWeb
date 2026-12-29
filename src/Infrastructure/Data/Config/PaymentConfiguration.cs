using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentConfiguration : IEntityTypeConfiguration<Payment>
{
    public void Configure(EntityTypeBuilder<Payment> builder)
    {
        builder.HasIndex(p => p.OrderId).IsUnique();
        builder.Property(p => p.BuyerId).IsRequired().HasMaxLength(256);
        builder.Property(p => p.Currency).IsRequired().HasMaxLength(3);
        builder.Property(p => p.InvoiceId).IsRequired().HasMaxLength(127);
        builder.Property(p => p.Salt).IsRequired().HasMaxLength(32);
        builder.Property(p => p.SavedPaymentMethodId).HasMaxLength(64);
        builder.Property(p => p.CardBrand).HasMaxLength(40);
        builder.Property(p => p.CardLastDigits).HasMaxLength(8);
        builder.Property(p => p.PayPalOrderId).HasMaxLength(64);
        builder.Property(p => p.PayPalOrderStatus).HasMaxLength(40);
        builder.Property(p => p.AuthorizationId).HasMaxLength(64);
        builder.Property(p => p.AuthorizationStatus).HasMaxLength(40);
        builder.Property(p => p.CaptureId).HasMaxLength(64);
        builder.Property(p => p.CaptureStatus).HasMaxLength(40);
        builder.Property(p => p.VoidStatus).HasMaxLength(40);
        builder.Property(p => p.LastError).HasMaxLength(1000);
        builder.Property(p => p.Amount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.AuthorizedAmount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.CapturedAmount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.PayPalFee).HasColumnType("decimal(18,2)");
        builder.Property(p => p.NetAmount).HasColumnType("decimal(18,2)");
        builder.HasMany(p => p.Refunds).WithOne().HasForeignKey(r => r.PaymentId);
    }
}

public class PaymentRefundConfiguration : IEntityTypeConfiguration<PaymentRefund>
{
    public void Configure(EntityTypeBuilder<PaymentRefund> builder)
    {
        builder.Property(r => r.IdempotencyKey).IsRequired().HasMaxLength(200);
        builder.HasIndex(r => new { r.OrderId, r.IdempotencyKey }).IsUnique();
        builder.Property(r => r.PayPalRefundId).HasMaxLength(64);
        builder.Property(r => r.Status).HasMaxLength(40);
        builder.Property(r => r.Currency).IsRequired().HasMaxLength(3);
        builder.Property(r => r.Amount).HasColumnType("decimal(18,2)");
    }
}

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> builder)
    {
        builder.HasKey(m => m.Id);
        builder.Property(m => m.Id).HasMaxLength(64);
        builder.Property(m => m.OwnerId).IsRequired().HasMaxLength(256);
        builder.Property(m => m.VaultId).IsRequired().HasMaxLength(64);
        builder.Property(m => m.Brand).HasMaxLength(40);
        builder.Property(m => m.LastDigits).HasMaxLength(8);
        builder.Property(m => m.Expiry).HasMaxLength(10);
        builder.HasIndex(m => m.OwnerId);
    }
}

public class ShopperVaultCustomerConfiguration : IEntityTypeConfiguration<ShopperVaultCustomer>
{
    public void Configure(EntityTypeBuilder<ShopperVaultCustomer> builder)
    {
        builder.HasKey(c => c.OwnerId);
        builder.Property(c => c.OwnerId).HasMaxLength(256);
        builder.Property(c => c.MerchantCustomerId).IsRequired().HasMaxLength(36);
        builder.Property(c => c.PayPalCustomerId).HasMaxLength(64);
    }
}
