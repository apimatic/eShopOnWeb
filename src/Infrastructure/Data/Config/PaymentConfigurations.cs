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
        builder.Property(p => p.Currency).IsRequired().HasMaxLength(8);
        builder.Property(p => p.Amount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.AuthorizedAmount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.CapturedAmount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.PayPalFee).HasColumnType("decimal(18,2)");
        builder.Property(p => p.NetAmount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.PayPalOrderId).HasMaxLength(64);
        builder.Property(p => p.AuthorizationId).HasMaxLength(64);
        builder.Property(p => p.AuthorizationStatus).HasMaxLength(32);
        builder.Property(p => p.CaptureId).HasMaxLength(64).IsRequired(false);
        builder.HasIndex(p => p.CaptureId);
        builder.Property(p => p.CaptureStatus).HasMaxLength(32);
        builder.Property(p => p.VoidStatus).HasMaxLength(32);
        builder.Property(p => p.CardBrand).HasMaxLength(32);
        builder.Property(p => p.CardLast4).HasMaxLength(8);
        builder.Property(p => p.PaymentMethodId).HasMaxLength(64);
    }
}

public class PaymentRefundConfiguration : IEntityTypeConfiguration<PaymentRefund>
{
    public void Configure(EntityTypeBuilder<PaymentRefund> builder)
    {
        builder.HasIndex(r => new { r.OrderId, r.IdempotencyKey }).IsUnique();
        builder.HasIndex(r => r.PayPalRefundId);
        builder.Property(r => r.BuyerId).IsRequired().HasMaxLength(256);
        builder.Property(r => r.IdempotencyKey).IsRequired().HasMaxLength(200);
        builder.Property(r => r.PayPalRefundId).IsRequired().HasMaxLength(64);
        builder.Property(r => r.Status).IsRequired().HasMaxLength(32);
        builder.Property(r => r.Currency).IsRequired().HasMaxLength(8);
        builder.Property(r => r.Amount).HasColumnType("decimal(18,2)");
    }
}

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> builder)
    {
        builder.HasIndex(m => m.OwnerId);
        builder.HasIndex(m => m.VaultTokenId).IsUnique();
        builder.Property(m => m.OwnerId).IsRequired().HasMaxLength(256);
        builder.Property(m => m.VaultTokenId).IsRequired().HasMaxLength(64);
        builder.Property(m => m.PayPalCustomerId).IsRequired().HasMaxLength(64);
        builder.Property(m => m.Brand).HasMaxLength(32);
        builder.Property(m => m.Last4).HasMaxLength(8);
        builder.Property(m => m.Expiry).HasMaxLength(8);
    }
}

public class PayPalCustomerLinkConfiguration : IEntityTypeConfiguration<PayPalCustomerLink>
{
    public void Configure(EntityTypeBuilder<PayPalCustomerLink> builder)
    {
        builder.HasIndex(c => c.OwnerId).IsUnique();
        builder.Property(c => c.OwnerId).IsRequired().HasMaxLength(256);
        builder.Property(c => c.PayPalCustomerId).IsRequired().HasMaxLength(64);
    }
}
