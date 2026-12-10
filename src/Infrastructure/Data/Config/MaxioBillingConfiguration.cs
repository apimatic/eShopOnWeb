using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioCustomerLinkConfiguration : IEntityTypeConfiguration<MaxioCustomerLink>
{
    public void Configure(EntityTypeBuilder<MaxioCustomerLink> builder)
    {
        builder.HasKey(l => l.UserId);
        builder.Property(l => l.UserId).HasMaxLength(450).IsRequired();
    }
}

public class MaxioSubscriptionLinkConfiguration : IEntityTypeConfiguration<MaxioSubscriptionLink>
{
    public void Configure(EntityTypeBuilder<MaxioSubscriptionLink> builder)
    {
        builder.HasKey(l => new { l.UserId, l.PlanHandle });
        builder.Property(l => l.UserId).HasMaxLength(450).IsRequired();
        builder.Property(l => l.PlanHandle).HasMaxLength(200).IsRequired();
        builder.Property(l => l.Reference).HasMaxLength(100).IsRequired();
        builder.HasIndex(l => l.MaxioSubscriptionId);
    }
}

public class MaxioPlanClaimConfiguration : IEntityTypeConfiguration<MaxioPlanClaim>
{
    public void Configure(EntityTypeBuilder<MaxioPlanClaim> builder)
    {
        builder.HasKey(c => c.PlanHandle);
        builder.Property(c => c.PlanHandle).HasMaxLength(200).IsRequired();
    }
}

public class MaxioCurrencyPriceClaimConfiguration : IEntityTypeConfiguration<MaxioCurrencyPriceClaim>
{
    public void Configure(EntityTypeBuilder<MaxioCurrencyPriceClaim> builder)
    {
        builder.HasKey(c => new { c.MaxioProductId, c.Currency });
        builder.Property(c => c.Currency).HasMaxLength(3).IsRequired();
    }
}
