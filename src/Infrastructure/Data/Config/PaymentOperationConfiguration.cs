using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentOperationConfiguration : IEntityTypeConfiguration<PaymentOperation>
{
    public void Configure(EntityTypeBuilder<PaymentOperation> builder)
    {
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasMaxLength(512);
        builder.Property(x => x.Operation).HasMaxLength(64);
        builder.Property(x => x.PayPalRequestId).HasMaxLength(108);
        builder.Property(x => x.Status).HasMaxLength(32);
        builder.Property(x => x.ReferenceId).HasMaxLength(255);
    }
}
