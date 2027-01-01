using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioWriteKeyConfiguration : IEntityTypeConfiguration<MaxioWriteKey>
{
    public void Configure(EntityTypeBuilder<MaxioWriteKey> builder)
    {
        builder.ToTable("MaxioWriteKeys");
        builder.HasKey(k => k.Key);
        builder.Property(k => k.Key).HasMaxLength(128).IsRequired();
        builder.Property(k => k.Operation).HasMaxLength(16).IsRequired();
        builder.Property(k => k.CallerReference).HasMaxLength(256).IsRequired();
        builder.Property(k => k.TargetHandle).HasMaxLength(256);
        builder.Property(k => k.ResultJson).IsRequired();
    }
}
