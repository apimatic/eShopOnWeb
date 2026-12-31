using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        // The primary key is what refuses a duplicate claim; the in-memory provider does not enforce unique indexes.
        builder.HasKey(c => c.Key);

        builder.Property(c => c.Key)
            .HasMaxLength(450);

        builder.Property(c => c.SubscriberReference)
            .IsRequired()
            .HasMaxLength(64);

        builder.Property(c => c.ProviderReference)
            .IsRequired()
            .HasMaxLength(450);

        builder.Property(c => c.PlanHandle)
            .HasMaxLength(256);

        builder.Property(c => c.Version)
            .IsConcurrencyToken();

        builder.HasIndex(c => c.SubscriberReference);
    }
}
