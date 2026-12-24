using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.Infrastructure.Data.Billing;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioCustomerLinkConfiguration : IEntityTypeConfiguration<MaxioCustomerLink>
{
    public void Configure(EntityTypeBuilder<MaxioCustomerLink> builder)
    {
        builder.ToTable("MaxioCustomerLinks");
        builder.HasKey(x => x.UserId);
        builder.Property(x => x.UserId).HasMaxLength(64);
        builder.Property(x => x.Reference).IsRequired().HasMaxLength(128);
        builder.HasIndex(x => x.Reference).IsUnique();
        builder.Property(x => x.Status).IsRequired().HasMaxLength(20);
        builder.Property(x => x.ClaimedUtc).IsRequired();
        builder.Property(x => x.CreatedUtc).IsRequired();
        builder.Property(x => x.UpdatedUtc).IsRequired();
    }
}

public class MaxioSubscriptionLinkConfiguration : IEntityTypeConfiguration<MaxioSubscriptionLink>
{
    public void Configure(EntityTypeBuilder<MaxioSubscriptionLink> builder)
    {
        builder.ToTable("MaxioSubscriptionLinks");
        builder.HasKey(x => x.ClaimKey);
        builder.Property(x => x.ClaimKey).HasMaxLength(256);
        builder.Property(x => x.UserId).IsRequired().HasMaxLength(64);
        builder.Property(x => x.PlanHandle).IsRequired().HasMaxLength(128);
        builder.Property(x => x.Reference).IsRequired().HasMaxLength(256);
        builder.HasIndex(x => x.Reference).IsUnique();
        builder.HasIndex(x => new { x.UserId, x.PlanHandle }).IsUnique();
        builder.Property(x => x.Status).IsRequired().HasMaxLength(20);
        builder.Property(x => x.PlanName).HasMaxLength(256);
        builder.Property(x => x.IntervalUnit).HasMaxLength(20);
        builder.Property(x => x.State).HasMaxLength(40);
        builder.Property(x => x.ClaimedUtc).IsRequired();
        builder.Property(x => x.CreatedUtc).IsRequired();
        builder.Property(x => x.UpdatedUtc).IsRequired();
    }
}