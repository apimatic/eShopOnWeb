using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Claims taken before a Maxio write. The primary key on the claim refuses the second caller.
/// </summary>
public class ClaimStore
{
    private readonly CatalogContext _db;

    public ClaimStore(CatalogContext db)
    {
        _db = db;
    }

    public async Task ClaimAsync(string key, CancellationToken ct)
    {
        _db.MaxioClaims.Add(new MaxioClaim { Key = key, CreatedAt = DateTimeOffset.UtcNow });
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            throw new DuplicateException("An identical request is already being processed.");
        }
    }

    public async Task ReleaseAsync(string key)
    {
        _db.ChangeTracker.Clear();
        var claim = await _db.MaxioClaims.FindAsync(new object[] { key }, CancellationToken.None);
        if (claim != null)
        {
            _db.MaxioClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
    }
}
