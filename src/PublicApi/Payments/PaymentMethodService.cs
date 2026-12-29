using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PaymentMethodService
{
    private readonly CatalogContext _db;
    private readonly PayPalGateway _gateway;
    private readonly PaymentLocks _locks;
    private readonly ILogger<PaymentMethodService> _logger;

    public PaymentMethodService(CatalogContext db, PayPalGateway gateway, PaymentLocks locks, ILogger<PaymentMethodService> logger)
    {
        _db = db;
        _gateway = gateway;
        _locks = locks;
        _logger = logger;
    }

    /// <summary>Opaque, stable PayPal customer id for a shopper (7..36 chars, [0-9a-zA-Z_-]); not reversible.</summary>
    public static string CustomerIdFor(string buyerId) =>
        "eshop" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("eshop-customer:" + buyerId)))[..24].ToLowerInvariant();

    /// <summary>Validates and normalises card input; returns the card with expiry as YYYY-MM.</summary>
    public static CardInput ValidateCard(string? number, string? expiry, string? securityCode, string? name)
    {
        var digits = Regex.Replace(number ?? "", @"[\s-]", "");
        if (!Regex.IsMatch(digits, @"^\d{13,19}$"))
            throw new PaymentException(400, "invalid_card", "Card number must be 13 to 19 digits.");
        if (!Regex.IsMatch(securityCode ?? "", @"^\d{3,4}$"))
            throw new PaymentException(400, "invalid_card", "Security code must be 3 or 4 digits.");
        var normalized = NormalizeExpiry(expiry);
        if (normalized == null)
            throw new PaymentException(400, "invalid_card", "Expiry must be YYYY-MM, MM/YY or MM/YYYY.");
        return new CardInput(digits, normalized, securityCode!, string.IsNullOrWhiteSpace(name) ? null : name.Trim());
    }

    private static string? NormalizeExpiry(string? e)
    {
        e = e?.Trim();
        if (string.IsNullOrEmpty(e)) return null;
        Match m;
        if ((m = Regex.Match(e, @"^(\d{4})-(\d{2})$")).Success) return Month(m.Groups[1].Value, m.Groups[2].Value);
        if ((m = Regex.Match(e, @"^(\d{2})/(\d{4})$")).Success) return Month(m.Groups[2].Value, m.Groups[1].Value);
        if ((m = Regex.Match(e, @"^(\d{2})/(\d{2})$")).Success) return Month("20" + m.Groups[2].Value, m.Groups[1].Value);
        return null;
    }

    private static string? Month(string year, string month) =>
        int.TryParse(month, out var mm) && mm is >= 1 and <= 12 ? $"{year}-{mm:00}" : null;

    public async Task<PaymentMethod> SaveAsync(string buyerId, CardInput card, CancellationToken ct)
    {
        // Saving another card is a new act every time: no read in front of it, a fresh request id per request.
        var vaulted = await _gateway.CreateVaultedCardAsync(CustomerIdFor(buyerId), card, "eshop-pm-" + Guid.NewGuid().ToString("N"), ct);
        var method = new PaymentMethod
        {
            BuyerId = buyerId,
            VaultId = vaulted.VaultId,
            Brand = vaulted.Brand,
            LastDigits = vaulted.LastDigits ?? card.Number[^4..],
            Expiry = vaulted.Expiry ?? card.Expiry,
            NameOnCard = vaulted.Name ?? card.Name
        };
        _db.PaymentMethods.Add(method);
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Saved card {PaymentMethodId} for shopper (PayPal vault id {VaultId})", method.PublicId, method.VaultId);
        return method;
    }

    public async Task<IReadOnlyList<PaymentMethod>> ListAsync(string buyerId, CancellationToken ct) =>
        await _db.PaymentMethods.AsNoTracking().Where(m => m.BuyerId == buyerId && m.DeletedAt == null).OrderBy(m => m.Id).ToListAsync(ct);

    public async Task DeleteAsync(string buyerId, string publicId, CancellationToken ct)
    {
        await _locks.RunAsync("pm:" + publicId, async () =>
        {
            var method = await _db.PaymentMethods.FirstOrDefaultAsync(m => m.PublicId == publicId && m.BuyerId == buyerId, ct);
            if (method == null) throw new PaymentException(404, "not_found", "Saved card not found.");
            if (method.DeletedAt != null) return true; // repeat: already deleted is the answer

            try
            {
                await _gateway.DeleteVaultedCardAsync(method.VaultId, ct);
            }
            catch (PaymentException ex) when (ex.OutcomeUnknown)
            {
                // Settle by reading the token back: gone means the delete took effect.
                if (await _gateway.VaultedCardExistsAsync(method.VaultId, ct)) throw;
            }
            catch (PaymentException ex) when (ex.StatusCode == 422 && ex.Code.Contains("NOT_FOUND", StringComparison.OrdinalIgnoreCase)) { }
            method.DeletedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Deleted saved card {PaymentMethodId}", publicId);
            return true;
        });
    }
}
