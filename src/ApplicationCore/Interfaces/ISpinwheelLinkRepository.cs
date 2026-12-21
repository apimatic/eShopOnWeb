using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.DebtAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Stores shopper-to-Spinwheel links. Reads are untracked snapshots; writes are guarded so that
/// concurrent requests for the same shopper (for example a mobile app retrying) cannot overwrite each other.
/// </summary>
public interface ISpinwheelLinkRepository
{
    Task<SpinwheelLink?> GetByBuyerIdAsync(string buyerId, CancellationToken cancellationToken = default);

    Task<SpinwheelLink?> GetBySpinwheelUserIdAsync(string spinwheelUserId, CancellationToken cancellationToken = default);

    /// <summary>Adds the link; returns false when another link for the shopper or Spinwheel user already exists.</summary>
    Task<bool> TryAddAsync(SpinwheelLink link, CancellationToken cancellationToken = default);

    /// <summary>
    /// Saves the link only if it still has <paramref name="expectedVersion"/> in the store;
    /// returns false when another request changed it first.
    /// </summary>
    Task<bool> TryUpdateAsync(SpinwheelLink link, Guid expectedVersion, CancellationToken cancellationToken = default);
}
