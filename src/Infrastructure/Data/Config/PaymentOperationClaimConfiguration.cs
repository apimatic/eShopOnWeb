using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentOperationClaimConfiguration : IEntityTypeConfiguration<PaymentOperationClaim>
{
    public void Configure(EntityTypeBuilder<PaymentOperationClaim> builder)
    {
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).HasMaxLength(512);
        builder.Property(c => c.Operation).IsRequired().HasMaxLength(64);
        builder.Property(c => c.Status).IsRequired().HasMaxLength(64);
        builder.Property(c => c.ResultReference).HasMaxLength(128);
    }
}
