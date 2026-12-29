using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class PlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public long PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class SubscriptionDto
{
    public int SubscriptionId { get; set; }
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public long PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public string State { get; set; } = string.Empty;
    public DateTimeOffset? NextBillingDate { get; set; }
}

public record PlanList(IReadOnlyList<PlanDto> Plans, bool Truncated);

/// <summary>A failure with the HTTP status the caller should see.</summary>
public class SubscriptionApiException : Exception
{
    public int StatusCode { get; }

    public SubscriptionApiException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>
/// A fixed set of locks picked by key hash, so two copies of the same write take turns.
/// Memory does not grow with the number of users. Process-local (see plan: known limit).
/// </summary>
public sealed class SubscriptionTurns
{
    private readonly System.Threading.SemaphoreSlim[] _locks =
        Enumerable.Range(0, 64).Select(_ => new System.Threading.SemaphoreSlim(1, 1)).ToArray();

    public async System.Threading.Tasks.Task<T> Take<T>(string key,
        Func<System.Threading.Tasks.Task<T>> work, System.Threading.CancellationToken ct)
    {
        var gate = _locks[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_locks.Length];
        await gate.WaitAsync(ct);
        try { return await work(); }
        finally { gate.Release(); }
    }
}
