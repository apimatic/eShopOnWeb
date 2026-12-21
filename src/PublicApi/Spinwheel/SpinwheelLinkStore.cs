using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.DebtManagerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Specifications;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>The shopper → Spinwheel user links, stored in the catalog database.</summary>
public sealed class SpinwheelLinkStore
{
    private readonly IRepository<SpinwheelLink> _links;

    public SpinwheelLinkStore(IRepository<SpinwheelLink> links)
    {
        _links = links;
    }

    public Task<SpinwheelLink?> FindByBuyerAsync(string buyerId, CancellationToken cancellationToken) =>
        _links.FirstOrDefaultAsync(new SpinwheelLinkByBuyerSpecification(buyerId), cancellationToken);

    public Task<SpinwheelLink?> FindBySpinwheelUserAsync(string spinwheelUserId, CancellationToken cancellationToken) =>
        _links.FirstOrDefaultAsync(new SpinwheelLinkBySpinwheelUserSpecification(spinwheelUserId), cancellationToken);

    /// <summary>The shopper's link, or a 409 telling them to link their Spinwheel user first.</summary>
    public async Task<SpinwheelLink> RequireAsync(string buyerId, CancellationToken cancellationToken) =>
        await FindByBuyerAsync(buyerId, cancellationToken)
        ?? throw DebtManagerException.Conflict(
            "No Spinwheel user is linked to your account yet. Link it first with PUT /api/debts/link.");

    /// <summary>
    /// Saves the link. Returns false when the database refused it as a duplicate (another request for
    /// the same shopper or Spinwheel user got there first); the caller re-reads and decides.
    /// </summary>
    public async Task<bool> TrySaveAsync(SpinwheelLink link, bool isNew, CancellationToken cancellationToken)
    {
        try
        {
            if (isNew)
            {
                await _links.AddAsync(link, cancellationToken);
            }
            else
            {
                await _links.UpdateAsync(link, cancellationToken);
            }
            return true;
        }
        catch (DbUpdateException)
        {
            return false;
        }
    }

    public Task SaveRefreshAsync(SpinwheelLink link, string refreshRequestId, DateTimeOffset requestedOn, CancellationToken cancellationToken)
    {
        link.StartRefresh(refreshRequestId, requestedOn);
        return _links.UpdateAsync(link, cancellationToken);
    }
}
