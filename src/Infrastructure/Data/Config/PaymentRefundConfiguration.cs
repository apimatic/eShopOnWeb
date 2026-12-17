using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentRefundConfiguration : IEntityTypeConfiguration<PaymentRefund>
{
    public void Configure(EntityTypeBuilder<PaymentRefund> builder)
    {
        builder.Property(r => r.RefundId)
            .IsRequired()
            .HasMaxLength(128);

        builder.Property(r => r.IdempotencyKey)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(r => r.Currency)
            .IsRequired()
            .HasMaxLength(10);

        builder.Property(r => r.Amount)
            .HasColumnType("decimal(18,2)");

        builder.HasIndex(r => new { r.PaymentId, r.IdempotencyKey })
            .IsUnique();
    }
}
