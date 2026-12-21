using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.DebtAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Data;

public class SpinwheelLinkRepository : ISpinwheelLinkRepository
{
    private readonly CatalogContext _db;

    public SpinwheelLinkRepository(CatalogContext db)
    {
        _db = db;
    }

    public Task<SpinwheelLink?> GetByBuyerIdAsync(string buyerId, CancellationToken cancellationToken = default) =>
        _db.SpinwheelLinks.AsNoTracking().FirstOrDefaultAsync(l => l.BuyerId == buyerId, cancellationToken);

    public Task<SpinwheelLink?> GetBySpinwheelUserIdAsync(string spinwheelUserId, CancellationToken cancellationToken = default) =>
        _db.SpinwheelLinks.AsNoTracking().FirstOrDefaultAsync(l => l.SpinwheelUserId == spinwheelUserId, cancellationToken);

    public async Task<bool> TryAddAsync(SpinwheelLink link, CancellationToken cancellationToken = default)
    {
        var entry = _db.SpinwheelLinks.Add(link);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException)
        {
            // A unique index (shopper or Spinwheel user) was violated by a concurrent request.
            return false;
        }
        finally
        {
            entry.State = EntityState.Detached;
        }
    }

    public async Task<bool> TryUpdateAsync(SpinwheelLink link, Guid expectedVersion, CancellationToken cancellationToken = default)
    {
        var entry = _db.SpinwheelLinks.Attach(link);
        entry.State = EntityState.Modified;
        entry.Property(l => l.Version).OriginalValue = expectedVersion;
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
        finally
        {
            entry.State = EntityState.Detached;
        }
    }
}
