using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class OrderPaymentConfiguration : IEntityTypeConfiguration<OrderPayment>
{
    public void Configure(EntityTypeBuilder<OrderPayment> builder)
    {
        builder.HasIndex(p => p.OrderId).IsUnique();
        builder.Property(p => p.Reference).HasMaxLength(64).IsRequired();
        builder.HasIndex(p => p.Reference);
        builder.Property(p => p.Currency).HasMaxLength(3).IsRequired();
        builder.Property(p => p.Amount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.AuthorizedAmount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.CapturedAmount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.PayPalFee).HasColumnType("decimal(18,2)");
        builder.Property(p => p.NetAmount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.PayPalOrderId).HasMaxLength(64);
        builder.Property(p => p.AuthorizationId).HasMaxLength(64);
        builder.Property(p => p.AuthorizationStatus).HasMaxLength(40);
        builder.Property(p => p.CaptureId).HasMaxLength(64);
        builder.Property(p => p.CaptureStatus).HasMaxLength(40);
        builder.Property(p => p.PaidWith).HasMaxLength(100);
    }
}

public class OrderRefundConfiguration : IEntityTypeConfiguration<OrderRefund>
{
    public void Configure(EntityTypeBuilder<OrderRefund> builder)
    {
        builder.HasIndex(r => new { r.OrderId, r.IdempotencyKey }).IsUnique();
        builder.Property(r => r.IdempotencyKey).HasMaxLength(200).IsRequired();
        builder.Property(r => r.Amount).HasColumnType("decimal(18,2)");
        builder.Property(r => r.Currency).HasMaxLength(3).IsRequired();
        builder.Property(r => r.RefundId).HasMaxLength(64);
        builder.Property(r => r.Status).HasMaxLength(40).IsRequired();
    }
}

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> builder)
    {
        builder.HasIndex(m => new { m.UserId, m.VaultId }).IsUnique();
        builder.Property(m => m.UserId).HasMaxLength(256).IsRequired();
        builder.Property(m => m.VaultId).HasMaxLength(64).IsRequired();
        builder.Property(m => m.Brand).HasMaxLength(40).IsRequired();
        builder.Property(m => m.LastDigits).HasMaxLength(8).IsRequired();
        builder.Property(m => m.Expiry).HasMaxLength(10);
    }
}

public class PayPalCustomerConfiguration : IEntityTypeConfiguration<PayPalCustomer>
{
    public void Configure(EntityTypeBuilder<PayPalCustomer> builder)
    {
        builder.HasIndex(c => c.UserId).IsUnique();
        builder.Property(c => c.UserId).HasMaxLength(256).IsRequired();
        builder.Property(c => c.CustomerId).HasMaxLength(64).IsRequired();
    }
}
