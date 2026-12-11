using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingCustomerClaimConfiguration : IEntityTypeConfiguration<BillingCustomerClaim>
{
    public void Configure(EntityTypeBuilder<BillingCustomerClaim> builder)
    {
        // The primary key IS the duplicate guard: one billing customer per user.
        builder.HasKey(c => c.UserId);
        BillingClaimColumns.Configure(builder);
    }
}

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        // The primary key IS the duplicate guard: one in-flight/active enrolment per (user, plan).
        builder.HasKey(c => new { c.UserId, c.PlanHandle });
        builder.Property(c => c.PlanHandle).IsRequired().HasMaxLength(255);
        BillingClaimColumns.Configure(builder);
    }
}

internal static class BillingClaimColumns
{
    public static void Configure<T>(EntityTypeBuilder<T> builder) where T : BillingClaim
    {
        builder.Property(c => c.UserId).IsRequired().HasMaxLength(450);
        builder.Property(c => c.Reference).IsRequired().HasMaxLength(255);
        builder.HasIndex(c => c.Reference).IsUnique();
        builder.Property(c => c.Status).IsRequired().HasConversion<string>().HasMaxLength(20);
        builder.Property(c => c.ConcurrencyStamp).IsConcurrencyToken();
    }
}
