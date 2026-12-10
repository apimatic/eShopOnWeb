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
        b.Property(p => p.CurrencyCode).HasMaxLength(3);
        b.Property(p => p.Amount).HasColumnType("decimal(18,2)");
        b.Property(p => p.AuthorizedAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.CapturedAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.PayPalFee).HasColumnType("decimal(18,2)");
        b.Property(p => p.NetAmount).HasColumnType("decimal(18,2)");
        b.HasMany(p => p.Refunds).WithOne().HasForeignKey(r => r.OrderPaymentId);
    }
}

public class PaymentRefundConfiguration : IEntityTypeConfiguration<PaymentRefund>
{
    public void Configure(EntityTypeBuilder<PaymentRefund> b)
    {
        b.Property(r => r.Amount).HasColumnType("decimal(18,2)");
        b.Property(r => r.IdempotencyKey).HasMaxLength(64).IsRequired();
        b.Ignore(r => r.CountsAgainstCapture);
        b.HasIndex(r => new { r.OrderPaymentId, r.IdempotencyKey }).IsUnique();
    }
}

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> b)
    {
        b.HasKey(m => m.Id);
        b.Property(m => m.Id).HasMaxLength(36);
        b.Property(m => m.BuyerId).IsRequired().HasMaxLength(256);
        b.HasIndex(m => m.BuyerId);
    }
}

public class PaymentOperationClaimConfiguration : IEntityTypeConfiguration<PaymentOperationClaim>
{
    public void Configure(EntityTypeBuilder<PaymentOperationClaim> b)
    {
        b.HasKey(c => c.Key);
        b.Property(c => c.Key).HasMaxLength(200);
    }
}
