using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Saved cards (Flow 2). Card details only pass through memory; the app stores the vault id and a safe description.</summary>
public sealed class PaymentMethodService
{
    private readonly CatalogContext _db;
    private readonly IPayPalGateway _paypal;
    private readonly ILogger<PaymentMethodService> _logger;

    public PaymentMethodService(CatalogContext db, IPayPalGateway paypal, ILogger<PaymentMethodService> logger)
    {
        _db = db;
        _paypal = paypal;
        _logger = logger;
    }

    public async Task<SavedPaymentMethod> SaveAsync(string? userName, CardInput? card, string? idempotencyKey, CancellationToken ct)
    {
        var user = OwnerHelper.RequireUser(userName);
        CardValidator.Validate(card);
        var key = string.IsNullOrWhiteSpace(idempotencyKey) ? null : idempotencyKey.Trim();
        if (key is { Length: > 128 })
        {
            throw PaymentException.BadRequest("idempotencyKey is too long (max 128).");
        }

        PaymentMethodClaim? claim = null;
        if (key is not null)
        {
            // claim -> PayPal call -> record
            claim = new PaymentMethodClaim { UserName = user, IdempotencyKey = key };
            try
            {
                _db.PaymentMethodClaims.Add(claim);
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (StoreClaims.IsDuplicate(ex))
            {
                _db.ChangeTracker.Clear();
                var existing = await _db.PaymentMethodClaims.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == user && c.IdempotencyKey == key, ct);
                var saved = existing?.PaymentMethodId is null
                    ? null
                    : await _db.SavedPaymentMethods.AsNoTracking().FirstOrDefaultAsync(m => m.Id == existing.PaymentMethodId && m.UserName == user, ct);
                return saved ?? throw PaymentException.Conflict("A request with this idempotencyKey is already in progress or its card was removed.");
            }
        }

        var requestId = key is null ? "eshop-pm-" + Guid.NewGuid().ToString("N") : "eshop-pm-" + Hash(ProcessNonce + "\n" + user + "\n" + key)[..40];
        VaultedCard vaulted;
        try
        {
            vaulted = await VaultWithRetryAsync(card!, "eshop-" + Hash(user)[..32], requestId, ct);
        }
        catch (Exception)
        {
            await ReleaseAsync(claim, ct);
            throw;
        }

        if (vaulted.PayerActionRequired)
        {
            await ReleaseAsync(claim, ct);
            throw PaymentException.PayerActionRequired();
        }

        var last4 = vaulted.Last4 ?? card!.Number![^4..];
        var method = new SavedPaymentMethod
        {
            Id = Guid.NewGuid().ToString("N"),
            UserName = user,
            VaultId = vaulted.VaultId,
            Brand = vaulted.Brand,
            Last4 = last4,
            Expiry = vaulted.Expiry ?? PayPalGateway.NormalizeExpiry(card!.Expiry),
        };
        _db.SavedPaymentMethods.Add(method);
        if (claim is not null)
        {
            claim.PaymentMethodId = method.Id;
        }

        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Saved payment method {PaymentMethodId} for user (brand {Brand}, last4 {Last4})", method.Id, method.Brand, method.Last4);
        return method;
    }

    public async Task<IReadOnlyList<SavedPaymentMethod>> ListAsync(string? userName, CancellationToken ct)
    {
        var user = OwnerHelper.RequireUser(userName);
        return await _db.SavedPaymentMethods.AsNoTracking().Where(m => m.UserName == user).OrderBy(m => m.CreatedAt).ToListAsync(ct);
    }

    public async Task<SavedPaymentMethod?> FindOwnedAsync(string? userName, string paymentMethodId, CancellationToken ct)
    {
        var user = OwnerHelper.RequireUser(userName);
        return await _db.SavedPaymentMethods.AsNoTracking().FirstOrDefaultAsync(m => m.Id == paymentMethodId && m.UserName == user, ct);
    }

    public async Task DeleteAsync(string? userName, string paymentMethodId, CancellationToken ct)
    {
        var user = OwnerHelper.RequireUser(userName);
        var method = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.Id == paymentMethodId && m.UserName == user, ct)
                     ?? throw PaymentException.NotFound("Saved card not found.");
        try
        {
            await _paypal.DeleteVaultedCardAsync(method.VaultId, ct);
        }
        catch (PayPalException ex) when (ex.PayPalStatus == 404)
        {
            // already gone at PayPal: deletion is idempotent
        }
        catch (PayPalException ex)
        {
            throw PaymentException.FromPayPal(ex, "Could not remove the card at PayPal.");
        }
        catch (PayPalConnectionException ex)
        {
            throw new PaymentException(502, "paypal_unreachable", "PayPal did not answer; the card was not removed. Try again.", null, ex);
        }

        _db.SavedPaymentMethods.Remove(method);
        await _db.SaveChangesAsync(ct);
    }

    private async Task<VaultedCard> VaultWithRetryAsync(CardInput card, string user, string requestId, CancellationToken ct)
    {
        try
        {
            return await _paypal.VaultCardAsync(card, user, requestId, ct);
        }
        catch (PayPalConnectionException)
        {
            // Outcome unknown: replay with the SAME request id so PayPal returns the earlier result instead of creating a second token.
            try
            {
                return await _paypal.VaultCardAsync(card, user, requestId, ct);
            }
            catch (PayPalConnectionException ex)
            {
                throw new PaymentException(502, "paypal_unreachable", "PayPal did not answer; the card may or may not have been saved. Retry with the same idempotencyKey.", null, ex);
            }
            catch (PayPalException ex)
            {
                throw PaymentException.FromPayPal(ex, "Card could not be saved.");
            }
        }
        catch (PayPalException ex)
        {
            throw PaymentException.FromPayPal(ex, "Card could not be saved.");
        }
    }

    private async Task ReleaseAsync(PaymentMethodClaim? claim, CancellationToken ct)
    {
        if (claim is null)
        {
            return;
        }

        _db.PaymentMethodClaims.Remove(claim);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    // A rebuilt store must not replay an older PayPal result for the same key; a persisted claim already guards repeats across restarts.
    private static readonly string ProcessNonce = Guid.NewGuid().ToString("N");

    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
