using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class OrderPaymentConfiguration : IEntityTypeConfiguration<OrderPayment>
{
    public void Configure(EntityTypeBuilder<OrderPayment> builder)
    {
        builder.HasKey(p => p.OrderId);
        builder.Property(p => p.OrderId).ValueGeneratedNever();
        builder.HasOne(p => p.Order).WithOne().HasForeignKey<OrderPayment>(p => p.OrderId).OnDelete(DeleteBehavior.Cascade);
        builder.Property(p => p.BuyerId).IsRequired().HasMaxLength(256);
        builder.HasIndex(p => p.BuyerId);
        builder.Property(p => p.State).IsRequired().HasMaxLength(32);
        builder.Property(p => p.RequestNonce).IsRequired().HasMaxLength(16);
        builder.Property(p => p.Currency).IsRequired().HasMaxLength(3);
        builder.Property(p => p.Amount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.CapturedAmount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.PayPalFee).HasColumnType("decimal(18,2)");
        builder.Property(p => p.NetAmount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.RefundedAmount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.PayPalOrderId).HasMaxLength(64);
        builder.Property(p => p.AuthorizationId).HasMaxLength(64);
        builder.Property(p => p.AuthorizationStatus).HasMaxLength(32);
        builder.Property(p => p.CaptureId).HasMaxLength(64);
        builder.Property(p => p.CaptureStatus).HasMaxLength(32);
        builder.Property(p => p.VoidStatus).HasMaxLength(32);
        builder.Property(p => p.CardBrand).HasMaxLength(32);
        builder.Property(p => p.CardLast4).HasMaxLength(4);
        builder.Property(p => p.OperatorNote).HasMaxLength(1000);
    }
}

public class PaymentClaimConfiguration : IEntityTypeConfiguration<PaymentClaim>
{
    public void Configure(EntityTypeBuilder<PaymentClaim> builder)
    {
        builder.HasKey(c => new { c.OrderId, c.Phase });
        builder.Property(c => c.Phase).HasMaxLength(16);
        builder.Property(c => c.Outcome).IsRequired().HasMaxLength(16);
        builder.Property(c => c.PayPalRequestId).HasMaxLength(128);
    }
}

public class RefundRecordConfiguration : IEntityTypeConfiguration<RefundRecord>
{
    public void Configure(EntityTypeBuilder<RefundRecord> builder)
    {
        builder.HasKey(r => new { r.OrderId, r.KeyHash });
        builder.Property(r => r.KeyHash).HasMaxLength(64);
        builder.Property(r => r.Amount).HasColumnType("decimal(18,2)");
        builder.Property(r => r.RefundId).HasMaxLength(64);
        builder.Property(r => r.Status).IsRequired().HasMaxLength(32);
        builder.Property(r => r.PayPalRequestId).IsRequired().HasMaxLength(128);
    }
}

public class RefundSequenceConfiguration : IEntityTypeConfiguration<RefundSequence>
{
    public void Configure(EntityTypeBuilder<RefundSequence> builder) => builder.HasKey(s => new { s.OrderId, s.Seq });
}

public class UserPaymentProfileConfiguration : IEntityTypeConfiguration<UserPaymentProfile>
{
    public void Configure(EntityTypeBuilder<UserPaymentProfile> builder)
    {
        builder.HasKey(p => p.BuyerId);
        builder.Property(p => p.BuyerId).HasMaxLength(256);
        builder.Property(p => p.MerchantCustomerId).IsRequired().HasMaxLength(64);
        builder.Property(p => p.RequestNonce).IsRequired().HasMaxLength(16);
        builder.Property(p => p.PayPalCustomerId).HasMaxLength(64);
    }
}

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> builder)
    {
        builder.HasKey(m => m.PaymentMethodId);
        builder.Property(m => m.PaymentMethodId).HasMaxLength(255);
        builder.Property(m => m.BuyerId).IsRequired().HasMaxLength(256);
        builder.HasIndex(m => m.BuyerId);
        builder.Property(m => m.Brand).HasMaxLength(32);
        builder.Property(m => m.Last4).HasMaxLength(4);
        builder.Property(m => m.Expiry).HasMaxLength(7);
    }
}
