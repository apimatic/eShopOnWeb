using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class OrderPaymentConfiguration : IEntityTypeConfiguration<OrderPayment>
{
    public void Configure(EntityTypeBuilder<OrderPayment> b)
    {
        b.HasKey(p => p.OrderId);
        b.Property(p => p.OrderId).ValueGeneratedNever();
        b.Property(p => p.BuyerId).IsRequired().HasMaxLength(256);
        b.Property(p => p.Status).IsRequired().HasMaxLength(40);
        b.Property(p => p.Amount).HasColumnType("decimal(18,2)");
        b.Property(p => p.CapturedAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.PayPalFee).HasColumnType("decimal(18,2)");
        b.Property(p => p.NetAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.LastError).HasMaxLength(1000);
        b.HasIndex(p => p.BuyerId);
    }
}

public class PaymentClaimConfiguration : IEntityTypeConfiguration<PaymentClaim>
{
    public void Configure(EntityTypeBuilder<PaymentClaim> b)
    {
        b.HasKey(c => new { c.OrderId, c.Kind });
        b.Property(c => c.Kind).HasMaxLength(20);
    }
}

public class RefundRecordConfiguration : IEntityTypeConfiguration<RefundRecord>
{
    public void Configure(EntityTypeBuilder<RefundRecord> b)
    {
        b.HasKey(r => new { r.OrderId, r.KeyHash });
        b.Property(r => r.KeyHash).HasMaxLength(64);
        b.Property(r => r.Amount).HasColumnType("decimal(18,2)");
    }
}

public class RefundSlotConfiguration : IEntityTypeConfiguration<RefundSlot>
{
    public void Configure(EntityTypeBuilder<RefundSlot> b) => b.HasKey(s => new { s.OrderId, s.Slot });
}

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> b)
    {
        b.HasKey(m => m.Id);
        b.Property(m => m.Id).HasMaxLength(40);
        b.Property(m => m.UserName).IsRequired().HasMaxLength(256);
        b.HasIndex(m => m.UserName);
    }
}

public class PaymentMethodClaimConfiguration : IEntityTypeConfiguration<PaymentMethodClaim>
{
    public void Configure(EntityTypeBuilder<PaymentMethodClaim> b)
    {
        b.HasKey(c => new { c.UserName, c.IdempotencyKey });
        b.Property(c => c.UserName).HasMaxLength(256);
        b.Property(c => c.IdempotencyKey).HasMaxLength(128);
    }
}
