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
using PayPalServerSdk.Models;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Saved cards: vaulted at PayPal; locally only the token id, owner and a safe description.</summary>
public class SavedCardService
{
    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly Converge _converge;
    private readonly ILogger<SavedCardService> _logger;

    public SavedCardService(CatalogContext db, PayPalGateway paypal, Converge converge, ILogger<SavedCardService> logger)
    {
        _db = db;
        _paypal = paypal;
        _converge = converge;
        _logger = logger;
    }

    public static string Describe(string? brand, string? last, string? expiry) =>
        $"{(string.IsNullOrWhiteSpace(brand) ? "Card" : brand)} ending {last}{(string.IsNullOrWhiteSpace(expiry) ? "" : $", expires {expiry}")}";

    public static SavedCardView ToView(SavedPaymentMethod m) => new()
    {
        PaymentMethodId = m.PaymentMethodId,
        Brand = m.Brand,
        LastDigits = m.LastDigits,
        Expiry = m.Expiry,
        Description = Describe(m.Brand, m.LastDigits, m.Expiry),
        CreatedAt = m.CreatedAt
    };

    public async Task<List<SavedCardView>> ListAsync(string owner)
    {
        var rows = await _db.SavedPaymentMethods.AsNoTracking()
            .Where(m => m.OwnerUserName == owner).OrderBy(m => m.Id).ToListAsync();
        return rows.Select(ToView).ToList();
    }

    public async Task<SavedCardView> SaveAsync(string owner, CardInput card)
    {
        card.Validate();
        var last4 = card.CleanNumber[^4..];
        var expiry = card.NormalizedExpiry!;

        // A repeat of the same save (double click) is one intent: the same owner, last four digits and expiry.
        // The turn is per owner so the first-ever save also creates the PayPal customer exactly once.
        var saved = await _converge.Once($"cards-{owner}",
            async afterFailure =>
            {
                var existing = await _db.SavedPaymentMethods.AsNoTracking()
                    .FirstOrDefaultAsync(m => m.OwnerUserName == owner && m.LastDigits == last4 && m.Expiry == expiry);
                if (existing is not null || !afterFailure) return existing;
                return await FindInVaultAfterFailureAsync(owner, last4, expiry);
            },
            async () =>
            {
                var link = await _db.PayPalCustomerLinks.FirstOrDefaultAsync(l => l.OwnerUserName == owner);
                var customer = link is null
                    ? new Customer { MerchantCustomerId = MerchantCustomerId(owner) }
                    : new Customer { Id = link.PayPalCustomerId };

                var token = await _paypal.CreatePaymentToken(
                    Guid.NewGuid().ToString("N"),   // stable across the SDK's own resends of this one call
                    new PaymentTokenRequestCard
                    {
                        Name = card.Name,
                        Number = card.CleanNumber,
                        Expiry = expiry,
                        SecurityCode = card.SecurityCode,
                        BillingAddress = Map(card.BillingAddress),
                    },
                    customer);

                if (string.IsNullOrEmpty(token.Id))
                    throw new PaymentException(502, "PayPal did not return a payment token.", true);

                if (link is null && !string.IsNullOrEmpty(token.Customer?.Id))
                {
                    _db.PayPalCustomerLinks.Add(new PayPalCustomerLink { OwnerUserName = owner, PayPalCustomerId = token.Customer!.Id! });
                }

                var entity = token.PaymentSource?.Card;
                var row = new SavedPaymentMethod
                {
                    PaymentMethodId = token.Id!,
                    OwnerUserName = owner,
                    Brand = BrandName(entity?.Brand),
                    LastDigits = entity?.LastDigits ?? last4,
                    Expiry = entity?.Expiry ?? expiry,
                    CreatedAt = DateTimeOffset.UtcNow
                };
                _db.SavedPaymentMethods.Add(row);
                await _db.SaveChangesAsync();
                _logger.LogInformation("Saved card {PaymentMethodId} for a shopper", row.PaymentMethodId);
                return row;
            });
        return ToView(saved);
    }

    public async Task DeleteAsync(string owner, string paymentMethodId)
    {
        // Ownership first: a card that is not the caller's is "not found", and PayPal is never called.
        var exists = await _db.SavedPaymentMethods.AsNoTracking()
            .AnyAsync(m => m.PaymentMethodId == paymentMethodId && m.OwnerUserName == owner);
        if (!exists) throw PaymentException.NotFound("Saved card");

        await _converge.Once($"cards-{owner}",
            async afterFailure =>
            {
                var row = await _db.SavedPaymentMethods.AsNoTracking()
                    .FirstOrDefaultAsync(m => m.PaymentMethodId == paymentMethodId && m.OwnerUserName == owner);
                if (row is null) return "deleted";
                if (!afterFailure) return null;
                try { await _paypal.GetPaymentToken(paymentMethodId); return null; }
                catch (PaymentException ex) when (ex.StatusCode == 404) { await RemoveRowAsync(owner, paymentMethodId); return "deleted"; }
                catch (PaymentException) { return null; }
            },
            async () =>
            {
                try { await _paypal.DeletePaymentToken(paymentMethodId); }
                catch (PaymentException ex) when (ex.StatusCode == 404) { /* already gone at PayPal: that is the goal */ }
                await RemoveRowAsync(owner, paymentMethodId);
                return "deleted";
            });
    }

    private async Task RemoveRowAsync(string owner, string paymentMethodId)
    {
        var rows = await _db.SavedPaymentMethods.Where(m => m.PaymentMethodId == paymentMethodId && m.OwnerUserName == owner).ToListAsync();
        _db.SavedPaymentMethods.RemoveRange(rows);
        await _db.SaveChangesAsync();
    }

    /// <summary>The first token for a shopper is created with a stable merchant customer id.</summary>
    private static string MerchantCustomerId(string owner) =>
        "eshop-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(owner)))[..24].ToLowerInvariant();

    /// <summary>
    /// After a create whose outcome is unknown: look through this shopper's vault (needs the PayPal customer id we stored
    /// on an earlier save) for a token we do not hold yet that matches the card's last digits and expiry.
    /// </summary>
    private async Task<SavedPaymentMethod?> FindInVaultAfterFailureAsync(string owner, string last4, string expiry)
    {
        try
        {
            var link = await _db.PayPalCustomerLinks.AsNoTracking().FirstOrDefaultAsync(l => l.OwnerUserName == owner);
            if (link is null) return null; // first save ever: there is no customer id to list by
            var known = (await _db.SavedPaymentMethods.AsNoTracking().Where(m => m.OwnerUserName == owner)
                .Select(m => m.PaymentMethodId).ToListAsync()).ToHashSet();
            for (var page = 1; page <= 10; page++)
            {
                var list = await _paypal.ListPaymentTokens(link.PayPalCustomerId, page);
                foreach (var t in list.PaymentTokens ?? [])
                {
                    var c = t.PaymentSource?.Card;
                    if (t.Id is null || known.Contains(t.Id) || c is null) continue;
                    if (c.LastDigits != last4 || c.Expiry != expiry) continue;
                    var row = new SavedPaymentMethod
                    {
                        PaymentMethodId = t.Id, OwnerUserName = owner, Brand = BrandName(c.Brand),
                        LastDigits = c.LastDigits, Expiry = c.Expiry, CreatedAt = DateTimeOffset.UtcNow
                    };
                    _db.SavedPaymentMethods.Add(row);
                    await _db.SaveChangesAsync();
                    return row;
                }
                if (page >= (list.TotalPages ?? 1)) break;
            }
        }
        catch (PaymentException) { /* the original failure is what the caller gets */ }
        return null;
    }

    internal static PayPalServerSdk.Models.Address? Map(BillingAddressInput? a) =>
        a is null || string.IsNullOrWhiteSpace(a.CountryCode)
            ? null
            : new PayPalServerSdk.Models.Address
            {
                AddressLine1 = a.AddressLine1, AddressLine2 = a.AddressLine2, AdminArea1 = a.AdminArea1,
                AdminArea2 = a.AdminArea2, PostalCode = a.PostalCode, CountryCode = a.CountryCode!
            };

    internal static string? BrandName(PayPalServerSdk.Models.Enums.CardBrand? brand) => brand?.Value;
}
