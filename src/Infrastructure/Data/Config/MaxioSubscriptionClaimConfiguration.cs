using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioSubscriptionClaimConfiguration : IEntityTypeConfiguration<MaxioSubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<MaxioSubscriptionClaim> builder)
    {
        // The primary key IS the duplicate-prevention claim: the store refuses a second
        // row for the same user, which is what stops a double-click reaching Maxio twice.
        builder.HasKey(c => c.UserId);

        builder.Property(c => c.UserId)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(c => c.SubscriptionReference)
            .IsRequired()
            .HasMaxLength(64);

        builder.Property(c => c.CreatedAtUtc)
            .IsRequired();
    }
}