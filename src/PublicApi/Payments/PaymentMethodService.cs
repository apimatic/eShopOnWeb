using System;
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

/// <summary>Saved cards: vaulted at PayPal, only an opaque id and a safe description are kept locally.</summary>
public class PaymentMethodService
{
    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly KeyedLock _locks;
    private readonly ILogger<PaymentMethodService> _logger;

    public PaymentMethodService(CatalogContext db, PayPalGateway paypal, KeyedLock locks, ILogger<PaymentMethodService> logger)
    {
        _db = db;
        _paypal = paypal;
        _locks = locks;
        _logger = logger;
    }

    public static SavedCardView ToView(SavedPaymentMethod m) =>
        new(m.Id, m.Brand, m.Last4, m.Expiry, $"{m.Brand} ending {m.Last4}", m.CreatedAt);

    public async Task<SavedCardView> SaveAsync(string owner, SaveCardRequest request, string? clientKey, CancellationToken ct)
    {
        var card = Validate(request);
        var last4 = card.Number![^4..];
        var fingerprint = Hash($"{owner}|{last4}|{card.Expiry}");

        using var _ = await _locks.AcquireAsync("cards:" + owner, CancellationToken.None);

        // A double-click (or a repeat of an ambiguous save) of the same card is one saved card.
        var existing = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.OwnerId == owner && m.Fingerprint == fingerprint, ct);
        if (existing is not null) return ToView(existing);

        var customerId = await _db.SavedPaymentMethods
            .Where(m => m.OwnerId == owner && m.PayPalCustomerId != null)
            .Select(m => m.PayPalCustomerId).FirstOrDefaultAsync(ct);

        var requestKey = clientKey is { Length: > 0 }
            ? Hash($"{owner}|{clientKey}")[..32]
            : Guid.NewGuid().ToString("N");
        var vaulted = await _paypal.SaveCardAsync(requestKey, card, customerId, CancellationToken.None);

        var row = new SavedPaymentMethod
        {
            OwnerId = owner,
            VaultTokenId = vaulted.VaultId,
            PayPalCustomerId = vaulted.CustomerId ?? customerId,
            Brand = vaulted.Brand,
            Last4 = vaulted.Last4,
            Expiry = vaulted.Expiry ?? card.Expiry,
            Fingerprint = fingerprint,
        };
        _db.SavedPaymentMethods.Add(row);
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Saved card {PaymentMethodId} ({Brand} ending {Last4}) for a shopper.", row.Id, row.Brand, row.Last4);
        return ToView(row);
    }

    public async Task<System.Collections.Generic.IReadOnlyList<SavedCardView>> ListAsync(string owner, CancellationToken ct) =>
        (await _db.SavedPaymentMethods.AsNoTracking().Where(m => m.OwnerId == owner).OrderBy(m => m.CreatedAt).ToListAsync(ct))
        .Select(ToView).ToList();

    public async Task<SavedPaymentMethod?> FindOwnedAsync(string owner, string id, CancellationToken ct) =>
        await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.Id == id && m.OwnerId == owner, ct);

    /// <returns>false when the caller has no such saved card.</returns>
    public async Task<bool> DeleteAsync(string owner, string id, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync("cards:" + owner, CancellationToken.None);
        var row = await FindOwnedAsync(owner, id, ct);
        if (row is null) return false;

        await _paypal.DeleteVaultTokenAsync(row.VaultTokenId, CancellationToken.None);
        _db.SavedPaymentMethods.Remove(row);
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Deleted saved card {PaymentMethodId}.", id);
        return true;
    }

    private static CardInput Validate(SaveCardRequest r)
    {
        var number = Regex.Replace(r.Number ?? "", @"[\s-]", "");
        if (!Regex.IsMatch(number, @"^\d{12,19}$")) throw new PaymentException(400, "A valid card number is required.");
        if (!Regex.IsMatch(r.Expiry ?? "", @"^\d{4}-(0[1-9]|1[0-2])$")) throw new PaymentException(400, "Card expiry must be formatted YYYY-MM.");
        if (!Regex.IsMatch(r.SecurityCode ?? "", @"^\d{3,4}$")) throw new PaymentException(400, "A valid security code is required.");
        return new CardInput
        {
            Number = number,
            Expiry = r.Expiry,
            SecurityCode = r.SecurityCode,
            Name = r.Name,
            BillingAddress = r.BillingAddress,
        };
    }

    public static CardInput ValidateOneOff(CardInput c) =>
        Validate(new SaveCardRequest(c.Number, c.Expiry, c.SecurityCode, c.Name, c.BillingAddress));

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
}
