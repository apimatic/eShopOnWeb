using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayPalServerSdk.Models;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

/// <summary>Saved cards: vault at PayPal, keep only the vault token id and safe display data.</summary>
public class SavedCardService
{
    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly KeyedLock _locks;
    private readonly PayPalOptions _options;
    private readonly ILogger<SavedCardService> _logger;

    public SavedCardService(CatalogContext db, PayPalGateway paypal, KeyedLock locks, IOptions<PayPalOptions> options,
        ILogger<SavedCardService> logger)
    {
        _db = db; _paypal = paypal; _locks = locks; _options = options.Value; _logger = logger;
    }

    public static SavedCardView ToView(SavedCard c) => new()
    {
        PaymentMethodId = c.PublicId,
        Brand = c.Brand,
        LastDigits = c.LastDigits,
        Expiry = c.Expiry,
        NameOnCard = c.NameOnCard,
        Description = PaymentHelpers.Describe(c.Brand, c.LastDigits, c.Expiry)
    };

    public async Task<List<SavedCardView>> ListAsync(string buyerId, CancellationToken ct)
        => (await _db.SavedCards.AsNoTracking().Where(c => c.BuyerId == buyerId && !c.IsRemoved).OrderBy(c => c.Id).ToListAsync(ct))
            .Select(ToView).ToList();

    public async Task<SavedCardView> SaveAsync(string buyerId, SaveCardRequest card, CancellationToken ct)
    {
        var number = PaymentHelpers.Digits(card.Number);
        var expiry = PaymentHelpers.NormalizeExpiry(card.Expiry);
        if (number.Length < 13 || number.Length > 19 || !number.All(char.IsDigit))
            throw new PaymentException(400, "INVALID_CARD_NUMBER", "The card number must be 13 to 19 digits.");
        if (expiry == null)
            throw new PaymentException(400, "INVALID_EXPIRY", "The expiry must look like 2030-12, 12/30 or 12/2030.");
        if (!string.IsNullOrEmpty(card.SecurityCode) && (card.SecurityCode.Length is < 3 or > 4 || !card.SecurityCode.All(char.IsDigit)))
            throw new PaymentException(400, "INVALID_SECURITY_CODE", "The security code must be 3 or 4 digits.");

        var last4 = number[^4..];
        using var _ = await _locks.AcquireAsync("cards:" + buyerId, ct);

        // A re-save after a removal must not reuse PayPal's 3h-held answer for the old (deleted) token.
        var generation = await _db.SavedCards.CountAsync(c => c.BuyerId == buyerId && c.LastDigits == last4 && c.Expiry == expiry, ct);
        var requestId = "esw-card-" + PaymentHelpers.Hash($"{buyerId}|{number}|{expiry}|{generation}", 40);

        var tokenRequestCard = new PaymentTokenRequestCard
        {
            Name = card.Name,
            Number = number,
            Expiry = expiry,
            SecurityCode = string.IsNullOrEmpty(card.SecurityCode) ? null : card.SecurityCode,
            BillingAddress = PayPalCards.Billing(card.BillingAddress)
        };

        PaymentTokenResponse token;
        try
        {
            token = await WriteWithRetryAsync(() => _paypal.CreatePaymentTokenAsync(requestId, PaymentHelpers.MerchantCustomerId(buyerId), tokenRequestCard));
        }
        catch (PayPalFailure f)
        {
            throw PaymentHelpers.ToPaymentException(f, "saving the card");
        }

        if (string.IsNullOrEmpty(token.Id))
            throw new PaymentException(502, "PAYPAL_ERROR", "PayPal did not return a saved-card id.");

        var existing = await _db.SavedCards.FirstOrDefaultAsync(c => c.BuyerId == buyerId && c.VaultTokenId == token.Id && !c.IsRemoved, ct);
        if (existing != null) return ToView(existing);

        var entity = token.PaymentSource?.Card;
        var saved = new SavedCard(buyerId, token.Id,
            entity?.Brand?.Value ?? null,
            entity?.LastDigits ?? last4,
            entity?.Expiry ?? expiry,
            entity?.Name ?? card.Name);
        _db.SavedCards.Add(saved);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Saved card {PaymentMethodId} for a shopper (vault token {Token})", saved.PublicId, saved.VaultTokenId);
        return ToView(saved);
    }

    public async Task<SavedCardView?> DeleteAsync(string buyerId, string paymentMethodId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync("cards:" + buyerId, ct);
        var card = await _db.SavedCards.FirstOrDefaultAsync(c => c.PublicId == paymentMethodId && c.BuyerId == buyerId, ct);
        if (card == null) return null;           // unknown, or somebody else's: indistinguishable
        if (card.IsRemoved) return ToView(card);  // repeat of a delete is a success

        try
        {
            await _paypal.DeletePaymentTokenAsync(card.VaultTokenId);
        }
        catch (PayPalFailure f) when (f.IsNotFound)
        {
            // already gone at PayPal: the delete has happened
        }
        catch (PayPalFailure f) when (f.OutcomeUnknown)
        {
            // settle against PayPal's own record: is the token still there?
            if (!await TokenGoneAsync(card.VaultTokenId)) throw PaymentHelpers.ToPaymentException(f, "removing the card");
        }
        catch (PayPalFailure f)
        {
            throw PaymentHelpers.ToPaymentException(f, "removing the card");
        }

        card.IsRemoved = true;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Removed saved card {PaymentMethodId}", card.PublicId);
        return ToView(card);
    }

    private async Task<bool> TokenGoneAsync(string tokenId)
    {
        try { await _paypal.DeletePaymentTokenAsync(tokenId); return true; }   // DELETE is idempotent at PayPal
        catch (PayPalFailure f) when (f.IsNotFound) { return true; }
        catch (PayPalFailure) { return false; }
    }

    /// <summary>One write, re-sent once with the same PayPal request id if its outcome is unknown (PayPal then answers with the original).</summary>
    private static async Task<T> WriteWithRetryAsync<T>(Func<Task<T>> write)
    {
        try { return await write(); }
        catch (PayPalFailure f) when (f.OutcomeUnknown) { return await write(); }
    }
}
