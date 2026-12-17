using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentOperationClaimConfiguration : IEntityTypeConfiguration<PaymentOperationClaim>
{
    public void Configure(EntityTypeBuilder<PaymentOperationClaim> builder)
    {
        builder.HasKey(c => new { c.OrderId, c.Operation });
        builder.Property(c => c.Operation).IsRequired().HasMaxLength(32);
        builder.Property(c => c.RequestId).IsRequired().HasMaxLength(108);
        builder.Property(c => c.Status).IsRequired().HasMaxLength(32);
    }
}
