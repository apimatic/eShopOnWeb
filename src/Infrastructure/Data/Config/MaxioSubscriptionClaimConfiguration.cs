using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioSubscriptionClaimConfiguration : IEntityTypeConfiguration<MaxioSubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<MaxioSubscriptionClaim> builder)
    {
        // The primary key IS the duplicate-prevention claim: one row per
        // (user, plan) subscription reference, refused by the store on the second
        // claim, before any Maxio call is made.
        builder.HasKey(c => c.Reference);

        builder.Property(c => c.Reference)
            .IsRequired()
            .HasMaxLength(450);

        builder.Property(c => c.UserId)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(c => c.PlanHandle)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(c => c.State)
            .HasMaxLength(64);
    }
}