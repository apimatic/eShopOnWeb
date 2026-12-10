using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentClaimConfiguration : IEntityTypeConfiguration<PaymentClaim>
{
    public void Configure(EntityTypeBuilder<PaymentClaim> builder)
    {
        builder.HasKey(c => c.Key);

        builder.Property(c => c.Key)
            .IsRequired()
            .HasMaxLength(200);

        builder.Property(c => c.Operation)
            .IsRequired()
            .HasMaxLength(32);
    }
}
