using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentRefundConfiguration : IEntityTypeConfiguration<PaymentRefund>
{
    public void Configure(EntityTypeBuilder<PaymentRefund> builder)
    {
        builder.ToTable("PaymentRefunds");
        builder.HasKey(r => r.Id);

        builder.Property(r => r.Currency)
            .IsRequired()
            .HasMaxLength(3);

        builder.Property(r => r.Amount)
            .IsRequired()
            .HasColumnType("decimal(18,2)");

        builder.Property(r => r.IdempotencyKey)
            .IsRequired()
            .HasMaxLength(10000);

        builder.Property(r => r.Reason)
            .HasMaxLength(255);

        builder.Property(r => r.PayPalRefundId)
            .IsRequired()
            .HasMaxLength(64);

        builder.Property(r => r.Status)
            .IsRequired()
            .HasMaxLength(32);

        builder.Property(r => r.PayPalFee)
            .HasColumnType("decimal(18,2)");

        builder.Property(r => r.NetAmount)
            .HasColumnType("decimal(18,2)");

        builder.Property(r => r.TotalRefundedAmount)
            .HasColumnType("decimal(18,2)");

        builder.HasIndex(r => r.OrderId);
    }
}
