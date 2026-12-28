using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk.Models;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class SavedCardService
{
    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly PayPalOptions _options;
    private readonly KeyedLock _lock;
    private readonly ILogger<SavedCardService> _logger;

    public SavedCardService(CatalogContext db, PayPalGateway paypal, PayPalOptions options, KeyedLock @lock, ILogger<SavedCardService> logger)
    {
        _db = db; _paypal = paypal; _options = options; _lock = @lock; _logger = logger;
    }

    /// <summary>Opaque per-shopper reference PayPal stores as merchant_customer_id (usernames contain characters it rejects).</summary>
    public static string MerchantCustomerId(string owner) =>
        "eshop" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(owner.ToLowerInvariant())))[..24].ToLowerInvariant();

    public async Task<SavedPaymentMethod> SaveAsync(string owner, CardDetails card, CancellationToken ct)
    {
        var expiry = card.Validate(requireSecurityCode: false);
        // Key: the shopper and the card they asked to save (keyed hash, not reversible) - a repeat or a double
        // click carries the same key and PayPal answers with the one token. Deleted cards bump the key so a
        // re-save after a delete is a new intent.
        return await _lock.RunAsync("pm:" + owner, async () =>
        {
            var deleted = await _db.SavedPaymentMethods.CountAsync(s => s.OwnerId == owner && s.DeletedAt != null, CancellationToken.None);
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(_options.ClientSecret!));
            var digest = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{owner}|{card.NormalizedNumber}|{expiry}|{deleted}")))[..40].ToLowerInvariant();
            var requestId = "eshop-pm-" + digest;

            var sdkCard = new PaymentTokenRequestCard
            {
                Name = card.Name,
                Number = card.NormalizedNumber,
                Expiry = expiry,
                SecurityCode = string.IsNullOrWhiteSpace(card.SecurityCode) ? null : card.SecurityCode,
                BillingAddress = card.BillingAddress?.ToSdk()
            };

            PaymentTokenResponse token;
            try
            {
                token = await _paypal.CreatePaymentToken(requestId, MerchantCustomerId(owner), sdkCard, CancellationToken.None);
            }
            catch (ProviderFailure f) when (f.OutcomeUnknown)
            {
                // dropped call: settle by repeating the same request id - PayPal holds one token for it
                token = await _paypal.CreatePaymentToken(requestId, MerchantCustomerId(owner), sdkCard, CancellationToken.None);
            }

            var tokenId = token.Id ?? throw new PaymentException(HttpStatusCode.BadGateway, "PAYPAL_UNEXPECTED", "PayPal did not return a saved-card id.");
            var existing = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.OwnerId == owner && s.PayPalTokenId == tokenId, CancellationToken.None);
            if (existing != null) return existing;

            var pc = token.PaymentSource?.Card;
            if (pc?.VerificationStatus is { } vs && vs.Is("FAILED"))
                throw PaymentException.Unprocessable("CARD_VERIFICATION_FAILED", "PayPal could not verify the card.");

            var row = new SavedPaymentMethod
            {
                OwnerId = owner,
                PayPalTokenId = tokenId,
                Brand = pc?.Brand?.Value ?? "UNKNOWN",
                Last4 = pc?.LastDigits ?? card.NormalizedNumber[^4..]
            };
            _db.SavedPaymentMethods.Add(row);
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Saved card {PaymentMethodId} for shopper (token {TokenId})", row.Id, tokenId);
            return row;
        });
    }

    public Task<List<SavedPaymentMethod>> ListAsync(string owner, CancellationToken ct) =>
        _db.SavedPaymentMethods.AsNoTracking().Where(s => s.OwnerId == owner && s.DeletedAt == null).OrderBy(s => s.Id).ToListAsync(ct);

    public Task<SavedPaymentMethod?> GetOwnedActiveAsync(string owner, int id, CancellationToken ct) =>
        _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.Id == id && s.OwnerId == owner && s.DeletedAt == null, ct);

    public async Task DeleteAsync(string owner, int id)
    {
        await _lock.RunAsync("pm:" + owner, async () =>
        {
            var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.Id == id && s.OwnerId == owner, CancellationToken.None)
                      ?? throw PaymentException.NotFound("Saved card");
            if (row.DeletedAt == null)
            {
                row.DeletedAt = DateTimeOffset.UtcNow; // unusable immediately, before PayPal is called
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            try
            {
                await _paypal.DeletePaymentToken(row.PayPalTokenId, CancellationToken.None);
            }
            catch (ProviderFailure f) when (f.IsNotFound) { /* already gone at PayPal: done */ }
            catch (ProviderFailure f) when (f.OutcomeUnknown)
            {
                try { await _paypal.GetPaymentToken(row.PayPalTokenId, CancellationToken.None); throw; }
                catch (ProviderFailure g) when (g.IsNotFound) { /* gone: success */ }
            }
            return true;
        });
    }
}
