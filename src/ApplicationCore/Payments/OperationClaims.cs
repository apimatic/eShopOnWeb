using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public enum ClaimOutcome
{
    /// <summary>This request now owns a fresh claim.</summary>
    Acquired,

    /// <summary>This request took over a claim whose earlier outcome is unknown; replay with its request id.</summary>
    Resumed,

    /// <summary>The operation already completed.</summary>
    AlreadyCompleted,

    /// <summary>Another request is performing the operation right now.</summary>
    Busy,

    /// <summary>A different operation holds the claim (e.g. a cancellation holds the order's settle claim).</summary>
    HeldByOtherOperation,
}

public sealed record ClaimResult(ClaimOutcome Outcome, OperationClaim Claim)
{
    public bool MayProceed => Outcome is ClaimOutcome.Acquired or ClaimOutcome.Resumed;
}

internal static class OperationClaims
{
    /// <summary>
    /// An in-progress claim untouched for longer than this belongs to a request that died before recording its
    /// result (the per-request provider budget is far shorter).
    /// </summary>
    public static readonly TimeSpan AbandonAfter = TimeSpan.FromMinutes(2);

    public static async Task<ClaimResult> ClaimOrResumeAsync(this IOperationClaimStore store, OperationClaim candidate,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var attempt = await store.TryClaimAsync(candidate, cancellationToken);
        if (attempt.Acquired)
        {
            return new ClaimResult(ClaimOutcome.Acquired, attempt.Claim);
        }

        var existing = attempt.Claim;
        if (!string.Equals(existing.Operation, candidate.Operation, StringComparison.Ordinal))
        {
            return new ClaimResult(ClaimOutcome.HeldByOtherOperation, existing);
        }

        if (existing.State == OperationClaimState.Completed)
        {
            return new ClaimResult(ClaimOutcome.AlreadyCompleted, existing);
        }

        if (existing.CanBeTakenOver(now, AbandonAfter) && await store.TryTakeOverAsync(existing, cancellationToken))
        {
            return new ClaimResult(ClaimOutcome.Resumed, existing);
        }

        return new ClaimResult(ClaimOutcome.Busy, existing);
    }

    public static string NewRequestId() => Guid.NewGuid().ToString("N");

    /// <summary>Lower-case hex SHA-256 of the value, truncated to <paramref name="length"/> characters.</summary>
    public static string Hash(string value, int length = 32)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes).ToLowerInvariant()[..length];
    }
}
