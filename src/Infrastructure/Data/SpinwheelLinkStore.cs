using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.DebtAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Data;

public class SpinwheelLinkStore : ISpinwheelLinkStore
{
    private readonly CatalogContext _dbContext;

    public SpinwheelLinkStore(CatalogContext dbContext)
    {
        _dbContext = dbContext;
    }

    public Task<SpinwheelLink?> FindByShopperAsync(string shopperName, CancellationToken ct = default) =>
        _dbContext.SpinwheelLinks.AsNoTracking().FirstOrDefaultAsync(l => l.ShopperName == shopperName, ct);

    public Task<SpinwheelLink?> FindBySpinwheelUserAsync(string spinwheelUserId, CancellationToken ct = default) =>
        _dbContext.SpinwheelLinks.AsNoTracking().FirstOrDefaultAsync(l => l.SpinwheelUserId == spinwheelUserId, ct);

    public async Task AddAsync(SpinwheelLink link, CancellationToken ct = default)
    {
        // The in-memory provider does not enforce unique indexes; check here as well (the database index is the real guard).
        if (await _dbContext.SpinwheelLinks.AnyAsync(l => l.ShopperName == link.ShopperName || l.SpinwheelUserId == link.SpinwheelUserId, ct))
            throw new DbUpdateException("A link already exists for this shopper or Spinwheel user.");

        _dbContext.SpinwheelLinks.Add(link);
        try
        {
            await _dbContext.SaveChangesAsync(ct);
        }
        finally
        {
            _dbContext.Entry(link).State = EntityState.Detached;
        }
    }

    public Task RecordRefreshAsync(string shopperName, int sequence, CancellationToken ct = default) =>
        AdvanceAsync(shopperName, l => l.RecordRefresh(sequence), ct);

    public Task RecordDeliveredAsync(string shopperName, int sequence, CancellationToken ct = default) =>
        AdvanceAsync(shopperName, l => l.RecordDelivered(sequence), ct);

    private async Task AdvanceAsync(string shopperName, Action<SpinwheelLink> advance, CancellationToken ct)
    {
        var link = await _dbContext.SpinwheelLinks.FirstOrDefaultAsync(l => l.ShopperName == shopperName, ct);
        if (link is null) return;
        await _dbContext.Entry(link).ReloadAsync(ct); // fresh values, even if this context saw the row before
        advance(link);
        await _dbContext.SaveChangesAsync(ct);        // updates only the columns that moved
        _dbContext.Entry(link).State = EntityState.Detached;
    }
}
