using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentMethodAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// Saved cards: the card itself lives only in PayPal's vault. The application keeps the vault token id plus a
/// safe description (brand, last four, expiry month) per shopper, which is also the ownership record: a shopper
/// can only see, use or delete cards that have a row under their own identity.
/// </summary>
public class SavedCardService
{
    private readonly PayPalGateway _paypal;
    private readonly PayPalSettings _settings;
    private readonly KeyedLock _locks;
    private readonly CatalogContext _db;
    private readonly ILogger<SavedCardService> _logger;

    public SavedCardService(PayPalGateway paypal, PayPalSettings settings, KeyedLock locks, CatalogContext db, ILogger<SavedCardService> logger)
    {
        _paypal = paypal;
        _settings = settings;
        _locks = locks;
        _db = db;
        _logger = logger;
    }

    /// <summary>The merchant-side customer reference sent to PayPal: derived from the identity, never the identity itself.</summary>
    private static string MerchantCustomerId(string buyerId) =>
        "shopper_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(buyerId))).ToLowerInvariant()[..32];

    private static string LockKey(string buyerId) => "cards:" + buyerId;

    private static SavedCardInfo ToInfo(SavedCard c) => new(c.PayPalTokenId, c.Brand, c.LastDigits, c.Expiry, c.Name);

    public async Task<IReadOnlyList<SavedCardInfo>> List(string buyerId, CancellationToken ct) =>
        (await _db.SavedCards.AsNoTracking().Where(c => c.BuyerId == buyerId).OrderBy(c => c.Id).ToListAsync(ct)).Select(ToInfo).ToList();

    public Task<SavedCardInfo> Save(string buyerId, CardRequestBody body, CancellationToken ct)
    {
        var card = CardValidation.ToCardInput(body);
        var last4 = card.Number[^4..];

        return _locks.RunAsync(LockKey(buyerId), async () =>
        {
            // Saving the same card again (double click, retry) finds the one already saved.
            var existing = await _db.SavedCards.AsNoTracking()
                .FirstOrDefaultAsync(c => c.BuyerId == buyerId && c.LastDigits == last4 && c.Expiry == card.Expiry, ct);
            if (existing is not null) return ToInfo(existing);

            // Deterministic from the user and the card they asked to save; keyed, so it reveals nothing about the card.
            var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(_settings.ClientSecret), Encoding.UTF8.GetBytes($"{buyerId}|{last4}|{card.Expiry}"));
            var requestId = "sv-" + Convert.ToHexString(mac).ToLowerInvariant()[..40];

            SavedCardInfo created;
            try
            {
                created = await _paypal.CreateSavedCard(MerchantCustomerId(buyerId), requestId, card, ct);
            }
            catch (PaymentException ex) when (ex.Code == "PAYPAL_REQUEST_ID_PREVIOUSLY_USED")
            {
                // PayPal holds the key for hours and refuses a changed request under it; we hold no such card, so start a new attempt.
                created = await _paypal.CreateSavedCard(MerchantCustomerId(buyerId), requestId + "-2", card, ct);
            }

            var row = new SavedCard
            {
                BuyerId = buyerId,
                PayPalTokenId = created.PaymentMethodId,
                Brand = created.Brand,
                LastDigits = created.LastDigits ?? last4,
                Expiry = created.Expiry ?? card.Expiry,
                Name = created.Name ?? card.Name
            };
            // A token a previous attempt already recorded is the same card: converge on that row.
            var dup = await _db.SavedCards.AsNoTracking().FirstOrDefaultAsync(c => c.PayPalTokenId == row.PayPalTokenId, ct);
            if (dup is not null)
            {
                if (dup.BuyerId != buyerId) throw new PaymentException(409, "This card could not be saved.", "CARD_CONFLICT");
                return ToInfo(dup);
            }
            _db.SavedCards.Add(row);
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Saved a card ending {Last4} for a shopper", last4);
            return ToInfo(row);
        }, ct);
    }

    /// <summary>Returns the card if it belongs to this shopper; otherwise a 404 that reveals nothing about other shoppers.</summary>
    public async Task<SavedCardInfo> RequireOwned(string buyerId, string paymentMethodId, CancellationToken ct)
    {
        var row = await _db.SavedCards.AsNoTracking().FirstOrDefaultAsync(c => c.BuyerId == buyerId && c.PayPalTokenId == paymentMethodId, ct);
        if (row is null) throw new PaymentException(404, "Saved card not found.", "PAYMENT_METHOD_NOT_FOUND");
        return ToInfo(row);
    }

    public Task Delete(string buyerId, string paymentMethodId, CancellationToken ct) =>
        _locks.RunAsync(LockKey(buyerId), async () =>
        {
            var row = await _db.SavedCards.FirstOrDefaultAsync(c => c.BuyerId == buyerId && c.PayPalTokenId == paymentMethodId, ct);
            if (row is null) throw new PaymentException(404, "Saved card not found.", "PAYMENT_METHOD_NOT_FOUND");

            try
            {
                await _paypal.DeleteSavedCard(paymentMethodId, ct);
            }
            catch (PaymentException ex) when (ex.StatusCode == 404)
            {
                // already gone from the vault: the outcome the caller wants
            }
            _db.SavedCards.Remove(row);
            await _db.SaveChangesAsync(CancellationToken.None);
            return true;
        }, ct);
}
