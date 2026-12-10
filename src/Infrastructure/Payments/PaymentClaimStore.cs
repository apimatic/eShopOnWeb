using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>
/// Durable single-flight claim backed by the application's own database. The primary key
/// is the deterministic operation key, so the store refuses a second concurrent claim.
/// </summary>
public class PaymentClaimStore : IPaymentClaimStore
{
    private readonly CatalogContext _context;

    public PaymentClaimStore(CatalogContext context)
    {
        _context = context;
    }

    public async Task<bool> TryClaimAsync(
        string key,
        string operation,
        int orderId,
        CancellationToken cancellationToken)
    {
        var claim = new PaymentClaim(key, operation, orderId);
        _context.PaymentClaims.Add(claim);

        try
        {
            await _context.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException)
        {
            _context.Entry(claim).State = EntityState.Detached;
            return false;
        }
        catch (InvalidOperationException)
        {
            _context.Entry(claim).State = EntityState.Detached;
            return false;
        }
        catch (ArgumentException)
        {
            // The in-memory provider raises this when the key is already present.
            _context.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    public async Task CompleteAsync(string key, string resultJson, CancellationToken cancellationToken)
    {
        var claim = await _context.PaymentClaims.FirstOrDefaultAsync(c => c.Key == key, cancellationToken);
        if (claim is null)
        {
            return;
        }

        claim.Complete(resultJson);
        await _context.SaveChangesAsync(cancellationToken);
    }

    public async Task ReleaseAsync(string key, CancellationToken cancellationToken)
    {
        var claim = await _context.PaymentClaims.FirstOrDefaultAsync(c => c.Key == key, cancellationToken);
        if (claim is null)
        {
            return;
        }

        _context.PaymentClaims.Remove(claim);
        await _context.SaveChangesAsync(cancellationToken);
    }

    public async Task<string?> GetResultAsync(string key, CancellationToken cancellationToken)
    {
        var claim = await _context.PaymentClaims
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Key == key, cancellationToken);

        return claim?.ResultJson;
    }
}
