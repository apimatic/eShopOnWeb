using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioSubscriptionClaimConfiguration : IEntityTypeConfiguration<MaxioSubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<MaxioSubscriptionClaim> builder)
    {
        // The composite primary key IS the duplicate-prevention claim (enforced by both the
        // InMemory and SqlServer providers — unique indexes are not enforced by InMemory), so
        // a second concurrent claim for the same user+plan is refused with a DbUpdateException.
        builder.HasKey(c => new { c.UserId, c.PlanHandle });

        builder.Property(c => c.UserId)
            .IsRequired()
            .HasMaxLength(450);

        builder.Property(c => c.PlanHandle)
            .IsRequired()
            .HasMaxLength(450);

        builder.Property(c => c.Reference)
            .IsRequired()
            .HasMaxLength(450);
    }
}