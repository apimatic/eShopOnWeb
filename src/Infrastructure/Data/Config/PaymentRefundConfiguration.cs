using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentRefundConfiguration : IEntityTypeConfiguration<PaymentRefund>
{
    public void Configure(EntityTypeBuilder<PaymentRefund> builder)
    {
        builder.HasKey(x => x.Id);
        builder.Property(x => x.IdempotencyKey).IsRequired().HasMaxLength(256);
        builder.Property(x => x.PayPalRefundId).HasMaxLength(255);
        builder.Property(x => x.Currency).HasMaxLength(16);
        builder.Property(x => x.Status).HasMaxLength(64);
        builder.Property(x => x.Amount).HasColumnType("decimal(18,2)");
    }
}
