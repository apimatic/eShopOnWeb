using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class OrderPaymentConfiguration : IEntityTypeConfiguration<OrderPayment>
{
    public void Configure(EntityTypeBuilder<OrderPayment> b)
    {
        b.HasKey(p => p.Id);
        b.HasIndex(p => p.OrderId).IsUnique();
        b.Property(p => p.Amount).HasColumnType("decimal(18,2)");
        b.Property(p => p.CapturedAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.PayPalFee).HasColumnType("decimal(18,2)");
        b.Property(p => p.NetAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.RefundedAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.Currency).HasMaxLength(3);
    }
}

public class PaymentClaimConfiguration : IEntityTypeConfiguration<PaymentClaim>
{
    public void Configure(EntityTypeBuilder<PaymentClaim> b)
    {
        b.HasKey(c => c.Key);
        b.Property(c => c.Key).HasMaxLength(128);
    }
}

public class PaymentRefundConfiguration : IEntityTypeConfiguration<PaymentRefund>
{
    public void Configure(EntityTypeBuilder<PaymentRefund> b)
    {
        b.HasKey(r => new { r.OrderId, r.CallerKey });
        b.Property(r => r.CallerKey).HasMaxLength(128);
        b.Property(r => r.Amount).HasColumnType("decimal(18,2)");
    }
}

public class RefundSlotConfiguration : IEntityTypeConfiguration<RefundSlot>
{
    public void Configure(EntityTypeBuilder<RefundSlot> b)
    {
        b.HasKey(r => new { r.OrderId, r.Sequence });
        b.Property(r => r.CallerKey).HasMaxLength(128);
        b.Property(r => r.Amount).HasColumnType("decimal(18,2)");
    }
}

public class SavedCardConfiguration : IEntityTypeConfiguration<SavedCard>
{
    public void Configure(EntityTypeBuilder<SavedCard> b)
    {
        b.HasKey(c => c.Id);
        b.Property(c => c.Id).HasMaxLength(64);
        b.Property(c => c.Owner).HasMaxLength(256).IsRequired();
        b.HasIndex(c => c.Owner);
    }
}

public class SavedCardClaimConfiguration : IEntityTypeConfiguration<SavedCardClaim>
{
    public void Configure(EntityTypeBuilder<SavedCardClaim> b)
    {
        b.HasKey(c => new { c.Owner, c.ClientRequestId });
        b.Property(c => c.Owner).HasMaxLength(256);
        b.Property(c => c.ClientRequestId).HasMaxLength(128);
    }
}
