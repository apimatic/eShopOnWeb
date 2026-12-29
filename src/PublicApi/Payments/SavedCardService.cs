using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class SavedCardService
{
    private readonly CatalogContext _db;
    private readonly IPayPalGateway _paypal;
    private readonly KeyedLocks _locks;
    private readonly ILogger<SavedCardService> _logger;

    public SavedCardService(CatalogContext db, IPayPalGateway paypal, KeyedLocks locks, ILogger<SavedCardService> logger)
    {
        _db = db; _paypal = paypal; _locks = locks; _logger = logger;
    }

    public static string CustomerIdFor(string buyerId)
    {
        // 7-36 chars of [0-9a-zA-Z_-]; derived from a stable id, never the e-mail address itself.
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(buyerId))).ToLowerInvariant();
        return "eshop_" + hash[..24];
    }

    public async Task<SavedPaymentMethod> SaveAsync(string buyerId, CardInput card, CancellationToken ct)
    {
        CardValidator.Validate(card);
        var vaulted = await _paypal.SaveCardAsync(CustomerIdFor(buyerId), card, ct);
        var m = new SavedPaymentMethod
        {
            BuyerId = buyerId,
            VaultId = vaulted.Id,
            CustomerId = vaulted.CustomerId,
            Brand = vaulted.Brand,
            LastDigits = vaulted.LastDigits ?? card.Number[^4..],
            Expiry = vaulted.Expiry ?? card.Expiry,
            HolderName = vaulted.Name ?? card.Name,
        };
        _db.SavedPaymentMethods.Add(m);
        await _db.SaveChangesAsync(ct);
        return m;
    }

    public Task<List<SavedPaymentMethod>> ListAsync(string buyerId, CancellationToken ct) =>
        _db.SavedPaymentMethods.AsNoTracking().Where(m => m.BuyerId == buyerId).OrderBy(m => m.Id).ToListAsync(ct);

    public Task<SavedPaymentMethod?> FindOwnedAsync(string buyerId, string paymentMethodId, CancellationToken ct) =>
        _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.BuyerId == buyerId && m.PaymentMethodId == paymentMethodId, ct);

    public Task DeleteAsync(string buyerId, string paymentMethodId, CancellationToken ct) =>
        _locks.RunAsync("pm:" + paymentMethodId, async () =>
        {
            var m = await FindOwnedAsync(buyerId, paymentMethodId, ct)
                    ?? throw PaymentException.NotFound("The saved card");
            try
            {
                await _paypal.DeleteVaultedCardAsync(m.VaultId, ct);
            }
            catch (PaymentException ex) when (ex.OutcomeUnknown || ex.StatusCode == 422)
            {
                // Dropped call, or PayPal says it no longer has it: the read decides.
                if (await _paypal.GetVaultedCardAsync(m.VaultId, ct) != null) throw;
            }
            _db.SavedPaymentMethods.Remove(m);
            await _db.SaveChangesAsync(ct);
            return 0;
        }, ct);
}

public static class CardValidator
{
    private static readonly Regex Expiry = new(@"^\d{4}-(0[1-9]|1[0-2])$", RegexOptions.Compiled);

    public static void Validate(CardInput c)
    {
        if (string.IsNullOrWhiteSpace(c.Number) || c.Number.Length is < 12 or > 19 || !c.Number.All(char.IsDigit))
            throw PaymentException.Invalid("Card number must be 12-19 digits.");
        if (string.IsNullOrWhiteSpace(c.Expiry) || !Expiry.IsMatch(c.Expiry))
            throw PaymentException.Invalid("Card expiry must be formatted YYYY-MM.");
        if (string.IsNullOrWhiteSpace(c.SecurityCode) || c.SecurityCode.Length is < 3 or > 4 || !c.SecurityCode.All(char.IsDigit))
            throw PaymentException.Invalid("Card security code must be 3-4 digits.");
    }

    /// <summary>Normalises caller input: strips spaces/dashes from the number and defaults the billing country.</summary>
    public static CardInput Normalise(string? number, string? expiry, string? securityCode, string? name, string? line1, string? city, string? state, string? postal, string? country) =>
        new((number ?? "").Replace(" ", "").Replace("-", ""), (expiry ?? "").Trim(), (securityCode ?? "").Trim(), name, line1, city, state, postal,
            string.IsNullOrWhiteSpace(country) ? "US" : country.Trim().ToUpperInvariant());
}
