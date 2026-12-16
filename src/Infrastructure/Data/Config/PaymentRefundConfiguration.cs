using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentRefundConfiguration : IEntityTypeConfiguration<PaymentRefund>
{
    public void Configure(EntityTypeBuilder<PaymentRefund> builder)
    {
        builder.Property(r => r.BuyerId).IsRequired().HasMaxLength(256);
        builder.Property(r => r.IdempotencyKey).IsRequired().HasMaxLength(256);
        builder.Property(r => r.Currency).IsRequired().HasMaxLength(3);
        builder.Property(r => r.Amount).HasColumnType("decimal(18,2)");
        builder.Property(r => r.Status).IsRequired().HasMaxLength(32);
        builder.Property(r => r.PayPalRefundId).HasMaxLength(64);
        builder.HasIndex(r => new { r.PaymentId, r.IdempotencyKey }).IsUnique();
        builder.HasIndex(r => r.OrderId);
        builder.HasIndex(r => r.PayPalRefundId);
    }
}
