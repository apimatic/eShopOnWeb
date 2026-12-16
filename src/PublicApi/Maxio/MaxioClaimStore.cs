using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed record MaxioClaim(string Key, bool Acquired, string? ExistingResult);

/// <summary>
/// Stores the claim for a write before the write is sent to Maxio. The store's
/// primary key refuses a second claim for the same request.
/// </summary>
public sealed class MaxioClaimStore
{
    private readonly CatalogContext _db;

    public MaxioClaimStore(CatalogContext db)
    {
        _db = db;
    }

    public static string ComputeKey(string operation, string owner, params string?[] parts)
    {
        var payload = new StringBuilder()
            .Append(operation)
            .Append('\n')
            .Append(owner);

        foreach (var part in parts)
        {
            payload.Append('\n').Append(part ?? string.Empty);
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload.ToString()));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public async Task<MaxioClaim> AcquireAsync(string key, string operation, CancellationToken cancellationToken)
    {
        var existing = await _db.MaxioRequestClaims
            .AsNoTracking()
            .FirstOrDefaultAsync(claim => claim.ClaimKey == key, cancellationToken);

        if (existing is not null)
        {
            return new MaxioClaim(key, false, existing.Result);
        }

        var now = DateTimeOffset.UtcNow;
        _db.MaxioRequestClaims.Add(new MaxioRequestClaim
        {
            ClaimKey = key,
            Operation = operation,
            Status = "InProgress",
            CreatedAt = now,
            UpdatedAt = now
        });

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return new MaxioClaim(key, true, null);
        }
        catch (DbUpdateException)
        {
            return await ReadExistingAsync(key, cancellationToken);
        }
        catch (InvalidOperationException)
        {
            return await ReadExistingAsync(key, cancellationToken);
        }
    }

    public async Task CompleteAsync(string key, string? result, CancellationToken cancellationToken)
    {
        var claim = await _db.MaxioRequestClaims
            .FirstOrDefaultAsync(item => item.ClaimKey == key, cancellationToken);

        if (claim is null)
        {
            return;
        }

        claim.Status = "Completed";
        claim.Result = result;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task ReleaseAsync(string key, CancellationToken cancellationToken)
    {
        var claim = await _db.MaxioRequestClaims
            .FirstOrDefaultAsync(item => item.ClaimKey == key, cancellationToken);

        if (claim is null)
        {
            return;
        }

        _db.MaxioRequestClaims.Remove(claim);
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task<MaxioClaim> ReadExistingAsync(string key, CancellationToken cancellationToken)
    {
        _db.ChangeTracker.Clear();

        var existing = await _db.MaxioRequestClaims
            .AsNoTracking()
            .FirstOrDefaultAsync(claim => claim.ClaimKey == key, cancellationToken);

        return new MaxioClaim(key, false, existing?.Result);
    }
}
