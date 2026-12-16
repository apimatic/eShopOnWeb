using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentRefundConfiguration : IEntityTypeConfiguration<PaymentRefund>
{
    public void Configure(EntityTypeBuilder<PaymentRefund> builder)
    {
        builder.HasKey(r => r.Id);

        builder.Property(r => r.PayPalRefundId)
            .IsRequired()
            .HasMaxLength(128);

        builder.Property(r => r.IdempotencyKey)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(r => r.Status)
            .IsRequired()
            .HasMaxLength(64);

        builder.Property(r => r.Currency)
            .IsRequired()
            .HasMaxLength(16);

        builder.Property(r => r.Amount).HasColumnType("decimal(18,2)");
        builder.Property(r => r.PayPalFee).HasColumnType("decimal(18,2)");
        builder.Property(r => r.NetAmount).HasColumnType("decimal(18,2)");
        builder.Property(r => r.TotalRefunded).HasColumnType("decimal(18,2)");
        builder.Property(r => r.Note).HasMaxLength(1000);
        builder.Property(r => r.PayPalInvoiceId).HasMaxLength(256);

        builder.HasIndex(r => new { r.OrderId, r.IdempotencyKey }).IsUnique();
    }
}
