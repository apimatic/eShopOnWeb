using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentClaimConfiguration : IEntityTypeConfiguration<PaymentClaim>
{
    public void Configure(EntityTypeBuilder<PaymentClaim> builder)
    {
        // The claim key IS the primary key: a second insert of the same key is refused by the store itself.
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key).HasMaxLength(200).ValueGeneratedNever();
    }
}
