using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.HasKey(c => c.UserKey);
        builder.Property(c => c.UserKey).HasMaxLength(256).ValueGeneratedNever();
        builder.Property(c => c.State).IsRequired().HasMaxLength(20);
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64);
        builder.Property(c => c.ConcurrencyToken).IsConcurrencyToken();
    }
}
