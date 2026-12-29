using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using PayPalServerSdk.Models;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>Saved cards live in PayPal's vault; the vault (listed per shopper) is the only source of truth.</summary>
public class SavedCardService : ISavedCardService
{
    private readonly CatalogContext _db;
    private readonly PayPalGateway _gateway;
    private readonly KeyedLocks _locks;
    private readonly ILogger<SavedCardService> _logger;

    public SavedCardService(CatalogContext db, PayPalGateway gateway, KeyedLocks locks, ILogger<SavedCardService> logger)
    {
        _db = db;
        _gateway = gateway;
        _locks = locks;
        _logger = logger;
    }

    /// <summary>
    /// Vault customer id derived from the authenticated shopper (never from the request): 21 chars of
    /// [0-9a-z] (PayPal wants 7-22 on create). Not card data.
    /// </summary>
    public static string CustomerIdFor(string shopperId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(shopperId.Trim().ToLowerInvariant()));
        return "u" + Convert.ToHexString(hash).ToLowerInvariant()[..20];
    }

    public static void ValidateCard(CardInput? card)
    {
        if (card is null) throw PaymentException.BadRequest("Card details are required.");
        if (string.IsNullOrWhiteSpace(card.Number) || !Regex.IsMatch(card.Number.Replace(" ", "").Replace("-", ""), @"^\d{13,19}$"))
            throw PaymentException.BadRequest("Card number must be 13-19 digits.");
        if (string.IsNullOrWhiteSpace(card.Expiry) || !Regex.IsMatch(card.Expiry, @"^\d{4}-(0[1-9]|1[0-2])$"))
            throw PaymentException.BadRequest("Card expiry must be formatted YYYY-MM.");
        if (string.IsNullOrWhiteSpace(card.SecurityCode) || !Regex.IsMatch(card.SecurityCode, @"^\d{3,4}$"))
            throw PaymentException.BadRequest("Card security code must be 3 or 4 digits.");
    }

    public static string NormalizeNumber(string number) => number.Replace(" ", "").Replace("-", "");

    public async Task<SavedCardView> SaveAsync(string shopperId, CardInput card, CancellationToken ct)
    {
        ValidateCard(card);
        var customerId = CustomerIdFor(shopperId);
        var number = NormalizeNumber(card.Number!);
        var last4 = number[^4..];

        // callers saving the same card take turns; the registry then answers whether it is already saved
        using var _ = await _locks.AcquireAsync("card:" + customerId, ct);
        var existing = await _db.SavedCards.FirstOrDefaultAsync(c => c.ShopperId == shopperId && c.DeletedAt == null
            && c.LastDigits == last4 && c.Expiry == card.Expiry, ct);
        if (existing is not null) return ToView(existing);

        try
        {
            var saved = await _gateway.CreateTokenAsync(customerId, Guid.NewGuid().ToString("N"), new PaymentTokenRequestCard
            {
                Name = string.IsNullOrWhiteSpace(card.Name) ? null : card.Name,
                Number = number,
                Expiry = card.Expiry,
                SecurityCode = card.SecurityCode
            }, ct);
            var row = await _db.SavedCards.FirstOrDefaultAsync(c => c.PayPalTokenId == saved.Id, ct);
            if (row is null)
            {
                row = new SavedCard { ShopperId = shopperId, PayPalTokenId = saved.Id };
                _db.SavedCards.Add(row);
            }
            row.DeletedAt = null;
            row.Brand = saved.Brand;
            row.LastDigits = saved.LastDigits ?? last4;
            row.Expiry = saved.Expiry ?? card.Expiry;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Saved card {TokenId}", saved.Id);
            return ToView(row);
        }
        catch (PayPalCallException ex)
        {
            throw PaymentFailures.Translate(ex);
        }
    }

    public async Task<SavedCardList> ListAsync(string shopperId, CancellationToken ct)
    {
        var truncated = false;
        // adopt tokens PayPal holds for this shopper that the registry does not know (e.g. a save whose answer
        // was lost); a token the shopper deleted stays hidden (tombstone) even while PayPal still lists it
        try
        {
            var vault = await _gateway.ListTokensAsync(CustomerIdFor(shopperId), ct);
            truncated = vault.Truncated;
            var known = (await _db.SavedCards.Where(c => c.ShopperId == shopperId).Select(c => c.PayPalTokenId).ToListAsync(ct)).ToHashSet();
            var adopted = false;
            foreach (var t in vault.Cards.Where(t => !known.Contains(t.Id)))
            {
                if (await _db.SavedCards.AnyAsync(c => c.PayPalTokenId == t.Id, ct)) continue;
                _db.SavedCards.Add(new SavedCard { ShopperId = shopperId, PayPalTokenId = t.Id, Brand = t.Brand, LastDigits = t.LastDigits, Expiry = t.Expiry });
                adopted = true;
            }
            if (adopted) await _db.SaveChangesAsync(ct);
        }
        catch (PayPalCallException ex)
        {
            _logger.LogWarning("Saved-card list: vault unavailable, serving the registry only: {Message}", ex.Message);
        }

        var rows = await _db.SavedCards.AsNoTracking()
            .Where(c => c.ShopperId == shopperId && c.DeletedAt == null).OrderBy(c => c.Id).ToListAsync(ct);
        return new SavedCardList(rows.Select(ToView).ToList(), rows.Count, truncated);
    }

    public async Task<bool> IsUsableAsync(string shopperId, string paymentMethodId, CancellationToken ct) =>
        await _db.SavedCards.AnyAsync(c => c.ShopperId == shopperId && c.PayPalTokenId == paymentMethodId && c.DeletedAt == null, ct);

    public async Task DeleteAsync(string shopperId, string paymentMethodId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync("card:" + CustomerIdFor(shopperId), ct);
        var row = await _db.SavedCards.FirstOrDefaultAsync(c => c.ShopperId == shopperId && c.PayPalTokenId == paymentMethodId && c.DeletedAt == null, ct);
        if (row is null) throw PaymentException.NotFound("No such saved card.");
        try
        {
            await _gateway.DeleteTokenAsync(paymentMethodId, ct);
        }
        catch (PayPalCallException ex) when (ex.HttpStatus == 404)
        {
            // already gone at PayPal: the delete happened
        }
        catch (PayPalCallException ex)
        {
            throw PaymentFailures.Translate(ex);
        }
        row.DeletedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    private static SavedCardView ToView(SavedCard c)
    {
        var brand = c.Brand ?? "Card";
        return new SavedCardView(c.PayPalTokenId, c.Brand, c.LastDigits, c.Expiry,
            $"{brand} ending in {c.LastDigits}" + (string.IsNullOrEmpty(c.Expiry) ? "" : $", expires {c.Expiry}"));
    }
}
