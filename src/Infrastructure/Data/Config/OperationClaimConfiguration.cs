using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class OperationClaimConfiguration : IEntityTypeConfiguration<OperationClaim>
{
    public void Configure(EntityTypeBuilder<OperationClaim> builder)
    {
        // The claim key IS the primary key: the store refuses a second claim for the same operation.
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key).HasMaxLength(200).ValueGeneratedNever();
        builder.HasIndex(c => c.Scope);
        builder.Property(c => c.Scope).HasMaxLength(200).IsRequired();
        builder.Property(c => c.Operation).HasMaxLength(32).IsRequired();
        builder.Property(c => c.RequestId).HasMaxLength(108).IsRequired();
        builder.Property(c => c.Amount).HasColumnType("decimal(18,2)");
        builder.Property(c => c.State).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(c => c.ResultReference).HasMaxLength(64);
        builder.Property(c => c.Version).IsConcurrencyToken();
    }
}
