using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioSubscriptionClaimConfiguration : IEntityTypeConfiguration<MaxioSubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<MaxioSubscriptionClaim> builder)
    {
        // Composite key (user + plan): the store refuses a second claim for the same
        // subscription, including under the EF InMemory provider.
        builder.HasKey(c => new { c.UserId, c.ProductHandle });

        builder.Property(c => c.UserId)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(c => c.ProductHandle)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(c => c.Reference)
            .IsRequired()
            .HasMaxLength(256);
    }
}