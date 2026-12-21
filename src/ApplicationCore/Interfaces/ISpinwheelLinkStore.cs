using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.DebtAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Stores which Spinwheel user each shopper linked. Reads are always fresh from the database, and the refresh
/// counters only ever move forward, so concurrent requests cannot wind them back.
/// </summary>
public interface ISpinwheelLinkStore
{
    Task<SpinwheelLink?> FindByShopperAsync(string shopperName, CancellationToken ct = default);
    Task<SpinwheelLink?> FindBySpinwheelUserAsync(string spinwheelUserId, CancellationToken ct = default);

    /// <summary>Adds the link. Throws when either side is already linked (unique per shopper and per Spinwheel user).</summary>
    Task AddAsync(SpinwheelLink link, CancellationToken ct = default);

    /// <summary>Raises the stored refresh number to at least <paramref name="sequence"/>.</summary>
    Task RecordRefreshAsync(string shopperName, int sequence, CancellationToken ct = default);

    /// <summary>Raises the stored delivered-refresh number to at least <paramref name="sequence"/>.</summary>
    Task RecordDeliveredAsync(string shopperName, int sequence, CancellationToken ct = default);
}
