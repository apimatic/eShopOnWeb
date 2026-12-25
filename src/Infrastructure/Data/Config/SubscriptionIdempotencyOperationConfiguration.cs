using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionIdempotencyOperationConfiguration : IEntityTypeConfiguration<SubscriptionIdempotencyOperation>
{
    public void Configure(EntityTypeBuilder<SubscriptionIdempotencyOperation> builder)
    {
        builder.ToTable("SubscriptionIdempotencyOperations", table => table.HasCheckConstraint(
            "CK_SubscriptionIdempotencyOperations_State",
            "([Status] = 0 AND [RemoteId] IS NULL) OR ([Status] = 1 AND [RemoteId] IS NOT NULL)"));
        builder.HasKey(operation => operation.Key).HasName("PK_SubscriptionIdempotencyOperations");
        builder.Property(operation => operation.Key)
            .HasMaxLength(200)
            .UseCollation("Latin1_General_100_BIN2")
            .ValueGeneratedNever();
        builder.Property(operation => operation.Status).IsConcurrencyToken();
    }
}
