using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentConfiguration : IEntityTypeConfiguration<Payment>
{
    public void Configure(EntityTypeBuilder<Payment> builder)
    {
        builder.HasIndex(p => p.OrderId).IsUnique();
        builder.Property(p => p.Currency).HasMaxLength(3).IsRequired();
        builder.Property(p => p.Amount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.CapturedAmount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.PayPalFee).HasColumnType("decimal(18,2)");
        builder.Property(p => p.NetAmount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.Status).HasMaxLength(20).IsRequired();
        foreach (var name in new[] { nameof(Payment.PayPalOrderId), nameof(Payment.AuthorizationId), nameof(Payment.CaptureId) })
            builder.Property(name).HasMaxLength(64);
        builder.Property(p => p.AuthorizationStatus).HasMaxLength(40);
        builder.Property(p => p.CaptureStatus).HasMaxLength(40);
        builder.Property(p => p.VoidStatus).HasMaxLength(40);
        builder.Property(p => p.SavedVaultId).HasMaxLength(64);
        builder.Property(p => p.CardBrand).HasMaxLength(40);
        builder.Property(p => p.CardLast4).HasMaxLength(4);
        builder.Property(p => p.LastError).HasMaxLength(500);
        builder.HasMany(p => p.Refunds).WithOne().HasForeignKey(r => r.PaymentId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(p => p.Refunds).AutoInclude();
    }
}

public class PaymentRefundConfiguration : IEntityTypeConfiguration<PaymentRefund>
{
    public void Configure(EntityTypeBuilder<PaymentRefund> builder)
    {
        builder.HasIndex(r => new { r.PaymentId, r.IdempotencyKey }).IsUnique();
        builder.Property(r => r.IdempotencyKey).HasMaxLength(200).IsRequired();
        builder.Property(r => r.RefundId).HasMaxLength(64);
        builder.Property(r => r.Status).HasMaxLength(40).IsRequired();
        builder.Property(r => r.Amount).HasColumnType("decimal(18,2)");
        builder.Property(r => r.Reason).HasMaxLength(255);
    }
}

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> builder)
    {
        builder.HasIndex(s => s.OwnerUserName);
        builder.Property(s => s.OwnerUserName).HasMaxLength(256).IsRequired();
        builder.Property(s => s.VaultId).HasMaxLength(64).IsRequired();
        builder.Property(s => s.PayPalCustomerId).HasMaxLength(64);
        builder.Property(s => s.Brand).HasMaxLength(40).IsRequired();
        builder.Property(s => s.Last4).HasMaxLength(4).IsRequired();
        builder.Property(s => s.Expiry).HasMaxLength(7);
    }
}
