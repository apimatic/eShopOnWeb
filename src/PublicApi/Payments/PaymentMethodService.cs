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

public record SavedCardView(string PaymentMethodId, string? Brand, string? LastDigits, string? Expiry, string Description);

public class PaymentMethodService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(90);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly PayPalSettings _settings;
    private readonly KeyedGate _gate;
    private readonly ILogger<PaymentMethodService> _logger;

    public PaymentMethodService(CatalogContext db, PayPalGateway paypal, PayPalSettings settings, KeyedGate gate, ILogger<PaymentMethodService> logger)
    {
        _db = db;
        _paypal = paypal;
        _settings = settings;
        _gate = gate;
        _logger = logger;
    }

    public async Task<SavedCardView> SaveAsync(string ownerId, CardPayload payload)
    {
        var card = CardValidator.Validate(payload);
        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;

        return await _gate.RunAsync($"vault-{ownerId}", async () =>
        {
            var customer = await _db.ShopperVaultCustomers.FirstOrDefaultAsync(c => c.OwnerId == ownerId, ct);
            if (customer is null)
            {
                customer = new ShopperVaultCustomer { OwnerId = ownerId, MerchantCustomerId = Guid.NewGuid().ToString("N") };
                _db.ShopperVaultCustomers.Add(customer);
                await _db.SaveChangesAsync(ct);
            }

            // The request id is derived from the shopper + card (keyed hash, never stored) and the count of the shopper's
            // earlier saves, so a repeat of the same save is settled by PayPal, while saving again after a delete is new.
            var generation = await _db.SavedPaymentMethods.CountAsync(m => m.OwnerId == ownerId, ct);
            var key = Hmac($"{ownerId}|{card.Number}|{card.Expiry}|{generation}");

            var setup = await WithOneResend(() => _paypal.CreateSetupTokenAsync("sv-" + key, card, customer.PayPalCustomerId,
                customer.MerchantCustomerId, ct));
            if (setup.PayerActionRequired)
                throw new PaymentException(422, "PAYER_ACTION_REQUIRED",
                    "PayPal requires the shopper to approve saving this card in a browser (payer action). This integration does not run approval round trips, so the card cannot be saved.");

            var token = await WithOneResend(() => _paypal.CreatePaymentTokenFromSetupAsync("pt-" + key, setup.Id,
                customer.PayPalCustomerId, customer.MerchantCustomerId, ct));

            if (customer.PayPalCustomerId is null && token.CustomerId is not null)
            {
                customer.PayPalCustomerId = token.CustomerId;
                await _db.SaveChangesAsync(ct);
            }

            var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.VaultId == token.Id && m.OwnerId == ownerId && m.DeletedAt == null, ct);
            if (row is null)
            {
                row = new SavedPaymentMethod
                {
                    OwnerId = ownerId, VaultId = token.Id, Brand = token.Brand, LastDigits = token.LastDigits, Expiry = token.Expiry ?? card.Expiry
                };
                // Fall back to the tail of the number only (never the whole number) if PayPal omitted it.
                row.LastDigits ??= card.Number[^4..];
                _db.SavedPaymentMethods.Add(row);
                await _db.SaveChangesAsync(ct);
            }

            _logger.LogInformation("Saved card {PaymentMethodId} (vault token {VaultId}).", row.Id, row.VaultId);
            return ToView(row);
        }, ct);
    }

    public async Task<IReadOnlyList<SavedCardView>> ListAsync(string ownerId, CancellationToken ct)
    {
        var rows = await _db.SavedPaymentMethods.Where(m => m.OwnerId == ownerId && m.DeletedAt == null)
            .OrderBy(m => m.CreatedAt).ToListAsync(ct);
        return rows.Select(ToView).ToList();
    }

    /// <summary>Returns false when the caller has no such card.</summary>
    public async Task<bool> DeleteAsync(string ownerId, string paymentMethodId)
    {
        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;
        return await _gate.RunAsync($"vault-{ownerId}", async () =>
        {
            var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.Id == paymentMethodId && m.OwnerId == ownerId, ct);
            if (row is null) return false;
            if (row.DeletedAt is not null) return true; // already removed: same success

            try
            {
                await _paypal.DeletePaymentTokenAsync(row.VaultId, ct);
            }
            catch (PaymentException ex) when (ex.StatusCode == 404)
            {
                // Already gone at PayPal: that is the outcome we wanted.
            }
            row.DeletedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Deleted saved card {PaymentMethodId}.", row.Id);
            return true;
        }, ct);
    }

    private static SavedCardView ToView(SavedPaymentMethod m)
        => new(m.Id, m.Brand, m.LastDigits, m.Expiry,
            $"{m.Brand ?? "Card"} ending {m.LastDigits}{(m.Expiry is null ? string.Empty : $" (exp {m.Expiry})")}");

    private string Hmac(string data)
    {
        using var h = new HMACSHA256(Encoding.UTF8.GetBytes(_settings.ClientSecret));
        return Convert.ToHexString(h.ComputeHash(Encoding.UTF8.GetBytes(data)))[..40].ToLowerInvariant();
    }

    private static async Task<T> WithOneResend<T>(Func<Task<T>> write)
    {
        try { return await write(); }
        catch (PaymentException ex) when (ex.UnknownOutcome && ex.Code is "PAYPAL_TIMEOUT" or "PAYPAL_UNREACHABLE")
        {
            return await write();
        }
    }
}
