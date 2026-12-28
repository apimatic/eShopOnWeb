using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed record SavedCardView(string PaymentMethodId, string? Brand, string? Last4, string? Expiry, DateTimeOffset CreatedAt);

public static class CardParsing
{
    /// <summary>Validates and normalises card input. Messages never echo card values.</summary>
    public static CardInput Parse(string? name, string? number, string? expiry, string? securityCode)
    {
        var digits = new string((number ?? string.Empty).Where(char.IsDigit).ToArray());
        if (digits.Length is < 12 or > 19) throw new PaymentRuleException(400, "Card number is not valid.");
        if (string.IsNullOrWhiteSpace(securityCode) || !Regex.IsMatch(securityCode.Trim(), @"^\d{3,4}$"))
            throw new PaymentRuleException(400, "Card security code is not valid.");
        return new CardInput(name, digits, NormalizeExpiry(expiry), securityCode.Trim());
    }

    public static string NormalizeExpiry(string? expiry)
    {
        var e = (expiry ?? string.Empty).Trim();
        var m = Regex.Match(e, @"^(\d{4})-(\d{2})$");
        if (m.Success) return Check(m.Groups[1].Value, m.Groups[2].Value);
        m = Regex.Match(e, @"^(\d{1,2})\s*/\s*(\d{2}|\d{4})$");
        if (m.Success)
        {
            var yr = m.Groups[2].Value.Length == 2 ? "20" + m.Groups[2].Value : m.Groups[2].Value;
            return Check(yr, m.Groups[1].Value.PadLeft(2, '0'));
        }
        throw new PaymentRuleException(400, "Card expiry must look like YYYY-MM or MM/YY.");
    }

    private static string Check(string year, string month)
    {
        var mo = int.Parse(month);
        if (mo is < 1 or > 12) throw new PaymentRuleException(400, "Card expiry month is not valid.");
        return $"{year}-{month}";
    }

    public static string Last4(string number) => number[^4..];
}

public class SavedCardService
{
    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly KeyedLock _locks;
    private readonly ILogger<SavedCardService> _log;

    public SavedCardService(CatalogContext db, PayPalGateway paypal, KeyedLock locks, ILogger<SavedCardService> log)
    {
        _db = db; _paypal = paypal; _locks = locks; _log = log;
    }

    private static SavedCardView View(SavedPaymentMethod s) => new(s.PayPalTokenId, s.Brand, s.Last4, s.Expiry, s.CreatedAt);

    public async Task<IReadOnlyList<SavedCardView>> ListAsync(string shopperId)
    {
        var rows = await _db.SavedPaymentMethods.AsNoTracking().Where(s => s.ShopperId == shopperId).OrderBy(s => s.Id).ToListAsync();
        return rows.Select(View).ToList();
    }

    public async Task<SavedCardView> SaveAsync(string shopperId, CardInput card, string? callerKey)
    {
        using var turn = await _locks.EnterAsync("shopper:" + shopperId);
        var last4 = CardParsing.Last4(card.Number);

        // Saving the same card twice (double click, retry) is one intent: answer with the card already saved.
        var existing = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.ShopperId == shopperId && s.Last4 == last4 && s.Expiry == card.Expiry);
        if (existing is not null) return View(existing);

        var shopperHash = Hash(shopperId);
        var customerId = await _db.SavedPaymentMethods.Where(s => s.ShopperId == shopperId).Select(s => s.PayPalCustomerId).FirstOrDefaultAsync();
        var requestId = $"eshop-card-{shopperHash[..16]}-{(string.IsNullOrWhiteSpace(callerKey) ? Guid.NewGuid().ToString("N") : Hash(callerKey)[..24])}";

        var token = await _paypal.CreateToken(card, customerId, shopperHash[..32], requestId);
        var row = new SavedPaymentMethod
        {
            ShopperId = shopperId,
            PayPalTokenId = token.TokenId,
            PayPalCustomerId = token.CustomerId,
            Brand = token.Brand,
            Last4 = token.Last4 ?? last4,
            Expiry = token.Expiry ?? card.Expiry,
        };
        _db.SavedPaymentMethods.Add(row);
        await _db.SaveChangesAsync();
        _log.LogInformation("Saved card {TokenId} for a shopper", token.TokenId);
        return View(row);
    }

    /// <summary>Returns the saved card only when it belongs to this shopper.</summary>
    public async Task<SavedPaymentMethod> RequireOwnedAsync(string shopperId, string paymentMethodId)
    {
        var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.PayPalTokenId == paymentMethodId && s.ShopperId == shopperId);
        return row ?? throw new PaymentRuleException(404, "Saved payment method not found.");
    }

    public async Task DeleteAsync(string shopperId, string paymentMethodId)
    {
        using var turn = await _locks.EnterAsync("shopper:" + shopperId);
        var row = await RequireOwnedAsync(shopperId, paymentMethodId);
        try
        {
            await _paypal.DeleteToken(row.PayPalTokenId);
        }
        catch (PayPalException ex) when (ex.Kind != PayPalFailure.Unavailable || ex.Status is null)
        {
            // Settle against PayPal's own record: a token it no longer lists is deleted, whatever the call reported.
            var remaining = await _paypal.ListTokenIds(row.PayPalCustomerId);
            if (remaining.Contains(row.PayPalTokenId)) throw;
        }
        _db.SavedPaymentMethods.Remove(row);
        await _db.SaveChangesAsync();
    }

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
}
