using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class UserSubscriptionConfiguration : IEntityTypeConfiguration<UserSubscription>
{
    public void Configure(EntityTypeBuilder<UserSubscription> builder)
    {
        builder.ToTable("UserSubscriptions");

        builder.Property(s => s.UserReference)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(s => s.PlanHandle)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(s => s.PlanName)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(s => s.State)
            .IsRequired()
            .HasMaxLength(64);

        builder.HasIndex(s => s.MaxioSubscriptionId)
            .IsUnique();

        builder.HasIndex(s => new { s.UserReference, s.PlanHandle });
    }
}
