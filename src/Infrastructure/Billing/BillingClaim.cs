using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal enum ClaimPhase { Claimed, Dispatching, Confirmed }

// A committed dispatch without a result is ambiguous, never permission to resend.
internal sealed class BillingClaim
{
    public required string Destination { get; init; }
    public required string Reference { get; init; }
    public required string UserId { get; init; }
    public string? ProductHandle { get; init; }
    public int? CustomerId { get; init; }
    public int? ProviderId { get; set; }
    public Guid Attempt { get; init; } = Guid.NewGuid();
    public ClaimPhase Phase { get; set; }
    public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset CheckAfter { get; set; } = DateTimeOffset.UtcNow.AddMinutes(1);
}

internal sealed class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        builder.ToTable("BillingClaims");
        builder.HasKey(x => new { x.Destination, x.Reference });
        builder.Property(x => x.Destination).HasMaxLength(64);
        builder.Property(x => x.Reference).HasMaxLength(80);
        builder.Property(x => x.Attempt).IsConcurrencyToken();
        builder.Property(x => x.Phase).IsConcurrencyToken();
        builder.HasIndex(x => new { x.Destination, x.Phase, x.CheckAfter });
    }
}

internal sealed class BillingReferences(MaxioSettings settings)
{
    public string Destination { get; } = Digest(string.IsNullOrEmpty(settings.BaseUrl)
        ? settings.Subdomain.ToLowerInvariant() : settings.BaseUrl.TrimEnd('/'));

    public static string Customer(string userId) => "eshop-c-" + Digest("eshop-v1", userId);
    public string Enrollment(string userId, string handle) =>
        "eshop-s-" + Digest("eshop-v1", userId, settings.ProductFamilyHandle, handle);

    private static string Digest(params string[] parts)
    {
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data, Encoding.UTF8);
        foreach (var part in parts) writer.Write(part); // length-prefixed, not delimiter dependent
        return Convert.ToHexString(SHA256.HashData(data.ToArray())).ToLowerInvariant();
    }
}
