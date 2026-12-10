using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.ClaimAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public enum ClaimAcquisition
{
    /// <summary>A fresh claim: nobody attempted this operation before.</summary>
    Acquired,
    /// <summary>A previous attempt ended with an unknown outcome or was abandoned; replay it with the same request id.</summary>
    TakenOver,
    /// <summary>Another caller is performing this operation right now.</summary>
    Busy,
    /// <summary>The operation already completed.</summary>
    Completed
}

public sealed record ClaimResult(ClaimAcquisition Acquisition, string? Reference);

/// <summary>
/// Claims on money-moving operations, held in the application's own store. The claim key is the primary key,
/// so the store refuses a second concurrent claim; see <see cref="OperationClaim"/>.
/// </summary>
public interface IOperationClaimStore
{
    Task<ClaimResult> TryAcquireAsync(string key, CancellationToken cancellationToken);

    Task CompleteAsync(string key, string? reference, CancellationToken cancellationToken);

    Task MarkUnknownAsync(string key, CancellationToken cancellationToken);

    /// <summary>Removes the claim, e.g. when PayPal refused the call so it may be tried again.</summary>
    Task ReleaseAsync(string key, CancellationToken cancellationToken);
}
