using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentConfiguration : IEntityTypeConfiguration<Payment>
{
    public void Configure(EntityTypeBuilder<Payment> builder)
    {
        builder.ToTable("Payments");
        builder.HasIndex(p => p.OrderId).IsUnique();

        builder.Property(p => p.Amount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.CapturedAmount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.PayPalFee).HasColumnType("decimal(18,2)");
        builder.Property(p => p.NetAmount).HasColumnType("decimal(18,2)");

        builder.Property(p => p.Currency).HasMaxLength(3).IsRequired();
        builder.Property(p => p.Status).HasConversion<string>().HasMaxLength(32);
        builder.Property(p => p.UnsettledOperation).HasConversion<string>().HasMaxLength(16);

        builder.Property(p => p.CardBrand).HasMaxLength(32);
        builder.Property(p => p.CardLastDigits).HasMaxLength(4);
        builder.Property(p => p.PayPalOrderId).HasMaxLength(64);
        builder.Property(p => p.PayPalOrderStatus).HasMaxLength(32);
        builder.Property(p => p.InvoiceId).HasMaxLength(127);
        builder.Property(p => p.AuthorizationId).HasMaxLength(64);
        builder.Property(p => p.OriginalAuthorizationId).HasMaxLength(64);
        builder.Property(p => p.AuthorizationStatus).HasMaxLength(32);
        builder.Property(p => p.CaptureId).HasMaxLength(64);
        builder.Property(p => p.CaptureStatus).HasMaxLength(32);
        builder.Property(p => p.FailureReason).HasMaxLength(2000);
        builder.Property(p => p.PayPalDebugId).HasMaxLength(64);

        builder.Metadata.FindNavigation(nameof(Payment.Refunds))?.SetPropertyAccessMode(PropertyAccessMode.Field);
        builder.HasMany(p => p.Refunds).WithOne().HasForeignKey(r => r.PaymentId).OnDelete(DeleteBehavior.Cascade);
    }
}

public class PaymentRefundConfiguration : IEntityTypeConfiguration<PaymentRefund>
{
    public void Configure(EntityTypeBuilder<PaymentRefund> builder)
    {
        builder.ToTable("PaymentRefunds");
        builder.HasIndex(r => new { r.PaymentId, r.IdempotencyKey });
        builder.Property(r => r.Amount).HasColumnType("decimal(18,2)");
        builder.Property(r => r.Currency).HasMaxLength(3).IsRequired();
        builder.Property(r => r.IdempotencyKey).HasMaxLength(64).IsRequired();
        builder.Property(r => r.Status).HasConversion<string>().HasMaxLength(16);
        builder.Property(r => r.PayPalRequestId).HasMaxLength(108);
        builder.Property(r => r.PayPalRefundId).HasMaxLength(64);
        builder.Property(r => r.PayPalStatus).HasMaxLength(32);
        builder.Property(r => r.FailureReason).HasMaxLength(2000);
        builder.Property(r => r.PayPalDebugId).HasMaxLength(64);
    }
}
