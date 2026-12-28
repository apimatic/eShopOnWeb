using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentConfiguration : IEntityTypeConfiguration<Payment>
{
    public void Configure(EntityTypeBuilder<Payment> b)
    {
        b.HasIndex(p => p.OrderId).IsUnique();
        b.Property(p => p.BuyerId).IsRequired().HasMaxLength(256);
        b.Property(p => p.Reference).IsRequired().HasMaxLength(32);
        b.Property(p => p.State).IsRequired().HasMaxLength(40);
        b.Property(p => p.Currency).IsRequired().HasMaxLength(3);
        b.Property(p => p.Amount).HasColumnType("decimal(18,2)");
        b.Property(p => p.CapturedAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.PayPalFee).HasColumnType("decimal(18,2)");
        b.Property(p => p.NetAmount).HasColumnType("decimal(18,2)");
        b.Property(p => p.PayPalOrderId).HasMaxLength(64);
        b.Property(p => p.AuthorizationId).HasMaxLength(64);
        b.Property(p => p.AuthorizationStatus).HasMaxLength(40);
        b.Property(p => p.CaptureId).HasMaxLength(64);
        b.Property(p => p.CaptureStatus).HasMaxLength(40);
        b.Property(p => p.PaymentSource).HasMaxLength(100);
        b.HasMany(p => p.Refunds).WithOne().HasForeignKey(r => r.PaymentId);
        b.Navigation(p => p.Refunds).AutoInclude();
    }
}

public class PaymentRefundConfiguration : IEntityTypeConfiguration<PaymentRefund>
{
    public void Configure(EntityTypeBuilder<PaymentRefund> b)
    {
        b.HasIndex(r => new { r.PaymentId, r.KeyToken }).IsUnique();
        b.Property(r => r.RefundId).IsRequired().HasMaxLength(64);
        b.Property(r => r.KeyToken).IsRequired().HasMaxLength(64);
        b.Property(r => r.Status).IsRequired().HasMaxLength(40);
        b.Property(r => r.Amount).HasColumnType("decimal(18,2)");
    }
}

public class SavedPaymentMethodConfiguration : IEntityTypeConfiguration<SavedPaymentMethod>
{
    public void Configure(EntityTypeBuilder<SavedPaymentMethod> b)
    {
        b.HasIndex(m => new { m.UserName, m.VaultId }).IsUnique();
        b.Property(m => m.UserName).IsRequired().HasMaxLength(256);
        b.Property(m => m.VaultId).IsRequired().HasMaxLength(64);
        b.Property(m => m.Brand).HasMaxLength(40);
        b.Property(m => m.LastDigits).HasMaxLength(8);
        b.Property(m => m.Expiry).HasMaxLength(10);
    }
}

public class VaultCustomerConfiguration : IEntityTypeConfiguration<VaultCustomer>
{
    public void Configure(EntityTypeBuilder<VaultCustomer> b)
    {
        b.HasIndex(v => v.UserName).IsUnique();
        b.Property(v => v.UserName).IsRequired().HasMaxLength(256);
        b.Property(v => v.CustomerId).IsRequired().HasMaxLength(36);
    }
}
