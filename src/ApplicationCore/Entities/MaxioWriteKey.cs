using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Keeps a caller's Idempotency-Key beside the outcome of a Maxio write that takes no
/// provider-side key member (switch plan, cancel). Same key = same request: the stored outcome is replayed.
/// </summary>
public class MaxioWriteKey
{
    public string Key { get; set; } = string.Empty;
    public string Operation { get; set; } = string.Empty;
    public string CallerReference { get; set; } = string.Empty;
    public int SubscriptionId { get; set; }
    public string? TargetHandle { get; set; }
    public string ResultJson { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}
