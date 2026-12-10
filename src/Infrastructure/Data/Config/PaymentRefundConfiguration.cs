using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentRefundConfiguration : IEntityTypeConfiguration<PaymentRefund>
{
    public void Configure(EntityTypeBuilder<PaymentRefund> builder)
    {
        builder.HasIndex(r => r.ProviderRefundId).IsUnique();
        builder.Property(r => r.ProviderRefundId).HasMaxLength(64).IsRequired();
        builder.Property(r => r.ProviderStatus).HasMaxLength(32).IsRequired();
        builder.Property(r => r.StatusReason).HasMaxLength(255);
        builder.Property(r => r.Amount).HasColumnType("decimal(18,2)");
        builder.Property(r => r.Currency).HasMaxLength(3).IsRequired();
        builder.Property(r => r.IdempotencyKeyHash).HasMaxLength(64).IsRequired();
        builder.Ignore(r => r.CountsAgainstBalance);
    }
}
