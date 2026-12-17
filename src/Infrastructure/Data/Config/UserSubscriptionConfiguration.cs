using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class UserSubscriptionConfiguration : IEntityTypeConfiguration<UserSubscription>
{
    public void Configure(EntityTypeBuilder<UserSubscription> builder)
    {
        builder.Property(entry => entry.UserId)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(entry => entry.UserName)
            .HasMaxLength(256);

        builder.Property(entry => entry.MaxioCustomerReference)
            .HasMaxLength(256);

        builder.Property(entry => entry.MaxioSubscriptionReference)
            .HasMaxLength(256);

        builder.Property(entry => entry.ProductHandle)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(entry => entry.ProductName)
            .HasMaxLength(256);

        builder.Property(entry => entry.State)
            .HasMaxLength(64);

        builder.Property(entry => entry.Currency)
            .HasMaxLength(16);

        builder.HasIndex(entry => new { entry.UserId, entry.ProductHandle })
            .IsUnique();

        builder.HasIndex(entry => entry.MaxioSubscriptionId);
    }
}
