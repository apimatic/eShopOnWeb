using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class UserMaxioSubscriptionConfiguration : IEntityTypeConfiguration<UserMaxioSubscription>
{
    public void Configure(EntityTypeBuilder<UserMaxioSubscription> builder)
    {
        // The composite primary key IS the idempotency claim: the store refuses a second subscribe
        // claim for the same user+plan (a unique index would NOT be refused by the in-memory provider).
        builder.HasKey(s => new { s.UserId, s.PlanHandle });

        builder.Property(s => s.UserId)
            .IsRequired()
            .HasMaxLength(128);

        builder.Property(s => s.PlanHandle)
            .IsRequired()
            .HasMaxLength(128);

        builder.Property(s => s.Reference)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(s => s.MaxioSubscriptionId);

        builder.Property(s => s.CreatedAt)
            .IsRequired();
    }
}