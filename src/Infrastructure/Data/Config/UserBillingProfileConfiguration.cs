using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class UserBillingProfileConfiguration : IEntityTypeConfiguration<UserBillingProfile>
{
    public void Configure(EntityTypeBuilder<UserBillingProfile> builder)
    {
        // The primary key IS the duplicate-prevention claim for customer creation:
        // the store refuses a second insert for the same user (in-memory provider and
        // SQL Server alike enforce primary keys).
        builder.HasKey(p => p.UserId);
        builder.Property(p => p.UserId).IsRequired().HasMaxLength(256);
        builder.Property(p => p.MaxioReference).IsRequired().HasMaxLength(128);
        builder.Property(p => p.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
        builder.Property(p => p.ClaimedAt).IsRequired();
    }
}