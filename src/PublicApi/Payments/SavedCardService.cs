using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>What the shopper sees of a saved card: enough to recognise it, never the number or security code.</summary>
public record SavedCardView(string PaymentMethodId, string Brand, string Last4, string Expiry, string? CardholderName, DateTimeOffset CreatedAt);

public class SavedCardService
{
    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly KeyedLock _locks;
    private readonly ILogger<SavedCardService> _logger;

    public SavedCardService(CatalogContext db, PayPalGateway paypal, KeyedLock locks, ILogger<SavedCardService> logger)
    {
        _db = db;
        _paypal = paypal;
        _locks = locks;
        _logger = logger;
    }

    /// <summary>A stable PayPal customer id (22 chars max) per shopper, derived from the shopper's identity.</summary>
    public static string CustomerIdFor(string ownerId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(ownerId.ToLowerInvariant()));
        return "u" + Convert.ToBase64String(hash).Replace('+', '-').Replace('/', '_').TrimEnd('=')[..21];
    }

    private static SavedCardView ToView(SavedPaymentMethod s) =>
        new(s.PayPalTokenId, s.Brand, s.Last4, s.Expiry, s.CardholderName, s.CreatedAt);

    public async Task<IReadOnlyList<SavedCardView>> ListAsync(string ownerId) =>
        (await _db.SavedPaymentMethods.AsNoTracking().Where(s => s.OwnerId == ownerId && s.DeletedAt == null)
            .OrderBy(s => s.Id).ToListAsync()).Select(ToView).ToList();

    public async Task<SavedCardView> SaveAsync(string ownerId, CardDetails card)
    {
        var digits = new string((card.Number ?? "").Where(char.IsDigit).ToArray());
        if (digits.Length is < 12 or > 19) throw PaymentException.Invalid("Card number is not valid.");
        if (string.IsNullOrWhiteSpace(card.Expiry) || card.Expiry.Length != 7 || card.Expiry[4] != '-')
            throw PaymentException.Invalid("Card expiry must be in YYYY-MM format.");
        if (string.IsNullOrWhiteSpace(card.SecurityCode)) throw PaymentException.Invalid("Card security code is required.");
        var last4 = digits[^4..];
        var clean = card with { Number = digits };

        using var _ = await _locks.AcquireAsync($"cards:{ownerId}");

        // Find first: the same card saved before (double click, repeated request) is the success.
        var mine = await _db.SavedPaymentMethods.Where(s => s.OwnerId == ownerId && s.Last4 == last4 && s.Expiry == card.Expiry).ToListAsync();
        if (mine.FirstOrDefault(s => s.DeletedAt == null) is { } existing) return ToView(existing);

        var customerId = CustomerIdFor(ownerId);

        VaultedCardInfo? vaulted = null;
        // A token PayPal holds for this shopper that we never recorded (an earlier call whose response was lost).
        try
        {
            var (remote, _) = await _paypal.ListCardsAsync(customerId);
            var known = (await _db.SavedPaymentMethods.Where(s => s.OwnerId == ownerId).Select(s => s.PayPalTokenId).ToListAsync()).ToHashSet();
            vaulted = remote.FirstOrDefault(r => !known.Contains(r.TokenId) && r.Last4 == last4 && r.Expiry == card.Expiry);
        }
        catch (PayPalException ex)
        {
            _logger.LogInformation("Vault lookup before save skipped ({Message})", ex.Message);
        }

        // Re-saving a card after deleting it must get a fresh PayPal request id, so the count of earlier rows is part of the key.
        vaulted ??= await _paypal.SaveCardAsync(customerId,
            $"eshop-pm-{customerId}-{last4}-{card.Expiry}-{mine.Count}", clean);

        if (vaulted.VerificationStatus == "FAILED")
            _logger.LogWarning("Vaulted card for shopper reported verification status FAILED");

        var row = new SavedPaymentMethod
        {
            OwnerId = ownerId,
            PayPalTokenId = vaulted.TokenId,
            PayPalCustomerId = vaulted.CustomerId ?? customerId,
            Brand = vaulted.Brand,
            Last4 = string.IsNullOrEmpty(vaulted.Last4) ? last4 : vaulted.Last4,
            Expiry = string.IsNullOrEmpty(vaulted.Expiry) ? card.Expiry : vaulted.Expiry,
            CardholderName = vaulted.Name ?? card.Name,
        };
        _db.SavedPaymentMethods.Add(row);
        await _db.SaveChangesAsync();
        _logger.LogInformation("Shopper saved a card: token {Token} brand {Brand}", row.PayPalTokenId, row.Brand);
        return ToView(row);
    }

    public async Task DeleteAsync(string ownerId, string paymentMethodId)
    {
        using var _ = await _locks.AcquireAsync($"cards:{ownerId}");
        var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.OwnerId == ownerId && s.PayPalTokenId == paymentMethodId && s.DeletedAt == null);
        if (row is null) throw PaymentException.NotFound("Saved payment method");
        await _paypal.DeleteCardAsync(row.PayPalTokenId);
        row.DeletedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync();
        _logger.LogInformation("Shopper deleted saved card token {Token}", row.PayPalTokenId);
    }
}
