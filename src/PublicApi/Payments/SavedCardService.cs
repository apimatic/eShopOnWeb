using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed record SavedCardView(string PaymentMethodId, string? Brand, string? LastDigits, string? Expiry, DateTimeOffset CreatedAt);

public sealed class SavedCardService
{
    private readonly CatalogContext _db;
    private readonly PayPalGateway _gateway;
    private readonly PayPalSettings _settings;
    private readonly KeyedLock _locks;
    private readonly ILogger<SavedCardService> _logger;

    public SavedCardService(CatalogContext db, PayPalGateway gateway, PayPalSettings settings, KeyedLock locks, ILogger<SavedCardService> logger)
    {
        _db = db; _gateway = gateway; _settings = settings; _locks = locks; _logger = logger;
    }

    /// <summary>A stable, non-identifying customer reference for a shopper (7-36 chars of [0-9a-zA-Z_-]).</summary>
    public static string CustomerIdFor(string buyerId) =>
        "eshop-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(buyerId.ToLowerInvariant())))[..24].ToLowerInvariant();

    public async Task<SavedCardView> SaveAsync(string buyerId, CardInput card, string? idempotencyKey, CancellationToken ct)
    {
        ValidateCard(card, requireSecurityCode: false);
        var customerId = CustomerIdFor(buyerId);
        return await _locks.RunAsync("cards:" + customerId, async () =>
        {
            var active = await _db.SavedCards.CountAsync(c => c.BuyerId == buyerId && c.DeletedAt == null, ct);
            if (active >= _settings.MaxSavedCardsPerShopper)
                throw PaymentException.Conflict("saved_card_limit", $"At most {_settings.MaxSavedCardsPerShopper} cards can be saved; remove one first.");

            // The key is what the request is for: this shopper saving this card. It is derived with a secret
            // so the card number can never be recovered from it; saving the same card again replays the same save.
            // A card removed earlier must not replay its old save (PayPal keeps request ids for hours): count earlier generations.
            var last4 = LastDigits(card.Number);
            var generation = await _db.SavedCards.CountAsync(c => c.BuyerId == buyerId && c.LastDigits == last4 && c.Expiry == card.Expiry && c.DeletedAt != null, ct);
            var requestId = "eshop-card-" + Fingerprint(buyerId, card, generation, idempotencyKey);
            var token = await _gateway.CreatePaymentTokenAsync(customerId, card, requestId, ct);

            var existing = await _db.SavedCards.FirstOrDefaultAsync(c => c.BuyerId == buyerId && c.VaultId == token.Id && c.DeletedAt == null, ct);
            if (existing is not null) return ToView(existing);

            var row = new SavedCard
            {
                BuyerId = buyerId, VaultId = token.Id, ProcessorCustomerId = token.CustomerId ?? "", Brand = token.Brand,
                LastDigits = token.LastDigits ?? LastDigits(card.Number), Expiry = token.Expiry ?? card.Expiry,
            };
            _db.SavedCards.Add(row);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Saved card {PaymentMethodId} for a shopper.", row.PaymentMethodId);
            return ToView(row);
        }, ct);
    }

    public async Task<IReadOnlyList<SavedCardView>> ListAsync(string buyerId, CancellationToken ct) =>
        (await _db.SavedCards.AsNoTracking().Where(c => c.BuyerId == buyerId && c.DeletedAt == null).OrderBy(c => c.Id).ToListAsync(ct))
        .Select(ToView).ToList();

    /// <summary>Resolves a saved card the caller owns and confirms PayPal's vault still holds it.</summary>
    public async Task<SavedCard> RequireUsableAsync(string buyerId, string paymentMethodId, CancellationToken ct)
    {
        var card = await _db.SavedCards.FirstOrDefaultAsync(c => c.PaymentMethodId == paymentMethodId && c.BuyerId == buyerId && c.DeletedAt == null, ct)
                   ?? throw PaymentException.NotFound("Saved card");
        var token = await _gateway.GetPaymentTokenAsync(card.VaultId, ct);
        if (token is null || (token.CustomerId is not null && token.CustomerId != card.ProcessorCustomerId))
            throw PaymentException.NotFound("Saved card");
        return card;
    }

    public async Task DeleteAsync(string buyerId, string paymentMethodId, CancellationToken ct)
    {
        var customerId = CustomerIdFor(buyerId);
        await _locks.RunAsync("cards:" + customerId, async () =>
        {
            var card = await _db.SavedCards.FirstOrDefaultAsync(c => c.PaymentMethodId == paymentMethodId && c.BuyerId == buyerId && c.DeletedAt == null, ct)
                       ?? throw PaymentException.NotFound("Saved card");

            async Task<bool> StillVaultedAsync() => await _gateway.GetPaymentTokenAsync(card.VaultId, ct) is not null;

            if (await StillVaultedAsync())
            {
                try
                {
                    await _gateway.DeletePaymentTokenAsync(card.VaultId, ct);
                }
                catch (PaymentException ex) when (ex.OutcomeUnknown || ex.ProviderRefusal)
                {
                    if (await StillVaultedAsync()) throw;   // the vault still holds it: a real failure
                }
            }

            card.DeletedAt = DateTimeOffset.UtcNow;   // tombstone: never offered or used again
            await _db.SaveChangesAsync(ct);
            return true;
        }, ct);
    }

    private static SavedCardView ToView(SavedCard c) => new(c.PaymentMethodId, c.Brand, c.LastDigits, c.Expiry, c.CreatedAt);

    public static void ValidateCard(CardInput? card, bool requireSecurityCode)
    {
        if (card is null) throw PaymentException.BadRequest("Card details are required.");
        var digits = new string((card.Number ?? "").Where(char.IsDigit).ToArray());
        if (digits.Length is < 12 or > 19) throw PaymentException.BadRequest("Card number is invalid.");
        if (string.IsNullOrWhiteSpace(card.Expiry) || !System.Text.RegularExpressions.Regex.IsMatch(card.Expiry, @"^\d{4}-(0[1-9]|1[0-2])$"))
            throw PaymentException.BadRequest("Card expiry must be formatted YYYY-MM.");
        if (requireSecurityCode && string.IsNullOrWhiteSpace(card.SecurityCode))
            throw PaymentException.BadRequest("Card security code is required.");
    }

    private string Fingerprint(string buyerId, CardInput card, int generation, string? idempotencyKey)
    {
        var digits = new string((card.Number ?? "").Where(char.IsDigit).ToArray());
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(_settings.ClientSecret!));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{buyerId.ToLowerInvariant()}|{digits}|{card.Expiry}|{generation}|{idempotencyKey}")))[..40].ToLowerInvariant();
    }

    private static string? LastDigits(string? number)
    {
        var d = new string((number ?? "").Where(char.IsDigit).ToArray());
        return d.Length >= 4 ? d[^4..] : null;
    }
}
