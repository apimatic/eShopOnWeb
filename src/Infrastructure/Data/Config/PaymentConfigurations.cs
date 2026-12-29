using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class OrderPaymentConfiguration : IEntityTypeConfiguration<OrderPayment>
{
    public void Configure(EntityTypeBuilder<OrderPayment> b)
    {
        b.HasIndex(p => p.OrderId).IsUnique();
        b.Property(p => p.Currency).HasMaxLength(3).IsRequired();
        b.Property(p => p.Amount).HasPrecision(18, 2);
        b.Property(p => p.AuthorizedAmount).HasPrecision(18, 2);
        b.Property(p => p.CapturedAmount).HasPrecision(18, 2);
        b.Property(p => p.PayPalFee).HasPrecision(18, 2);
        b.Property(p => p.NetAmount).HasPrecision(18, 2);
        b.Property(p => p.PayPalOrderId).HasMaxLength(64);
        b.Property(p => p.PaymentMethodId).HasMaxLength(64);
        b.Property(p => p.AuthorizationId).HasMaxLength(64);
        b.Property(p => p.AuthorizationStatus).HasMaxLength(32);
        b.Property(p => p.CaptureId).HasMaxLength(64);
        b.Property(p => p.CaptureStatus).HasMaxLength(32);
        b.HasIndex(p => p.CaptureId);
    }
}

public class OrderRefundConfiguration : IEntityTypeConfiguration<OrderRefund>
{
    public void Configure(EntityTypeBuilder<OrderRefund> b)
    {
        b.HasIndex(r => new { r.OrderId, r.KeyDigest }).IsUnique();
        b.Property(r => r.KeyDigest).HasMaxLength(64).IsRequired();
        b.Property(r => r.PayPalRefundId).HasMaxLength(64).IsRequired();
        b.Property(r => r.Amount).HasPrecision(18, 2);
        b.Property(r => r.Currency).HasMaxLength(3).IsRequired();
        b.Property(r => r.Status).HasMaxLength(32).IsRequired();
    }
}

public class SavedCardConfiguration : IEntityTypeConfiguration<SavedCard>
{
    public void Configure(EntityTypeBuilder<SavedCard> b)
    {
        b.HasIndex(c => c.PaymentMethodId).IsUnique();
        b.HasIndex(c => c.OwnerId);
        b.Property(c => c.PaymentMethodId).HasMaxLength(64).IsRequired();
        b.Property(c => c.OwnerId).HasMaxLength(256).IsRequired();
        b.Property(c => c.VaultTokenId).HasMaxLength(64).IsRequired();
        b.Property(c => c.VaultCustomerId).HasMaxLength(64);
        b.Property(c => c.Brand).HasMaxLength(32).IsRequired();
        b.Property(c => c.Last4).HasMaxLength(4).IsRequired();
        b.Property(c => c.Expiry).HasMaxLength(7);
    }
}
