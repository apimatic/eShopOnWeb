using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingCustomerLinkConfiguration : IEntityTypeConfiguration<BillingCustomerLink>
{
    public void Configure(EntityTypeBuilder<BillingCustomerLink> builder)
    {
        // The primary key IS the duplicate guard: a second claim for the same reference is refused by the store
        // (both SQL Server and the in-memory provider enforce key uniqueness).
        builder.HasKey(l => l.CustomerReference);
        builder.Property(l => l.CustomerReference).HasMaxLength(255).ValueGeneratedNever();
        builder.Property(l => l.UserName).IsRequired().HasMaxLength(256);
        builder.Property(l => l.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(l => l.Version).IsConcurrencyToken();
    }
}

public class SubscriptionEnrollmentConfiguration : IEntityTypeConfiguration<SubscriptionEnrollment>
{
    public void Configure(EntityTypeBuilder<SubscriptionEnrollment> builder)
    {
        builder.HasKey(e => e.CustomerReference);
        builder.Property(e => e.CustomerReference).HasMaxLength(255).ValueGeneratedNever();
        builder.Property(e => e.PlanHandle).IsRequired().HasMaxLength(255);
        builder.Property(e => e.SubscriptionReference).HasMaxLength(255);
        builder.Property(e => e.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(e => e.Version).IsConcurrencyToken();
    }
}
