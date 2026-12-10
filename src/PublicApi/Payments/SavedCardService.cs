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

public static class CardValidator
{
    /// <summary>Validates and normalizes card input (expiry to YYYY-MM). Error messages never echo card values.</summary>
    public static CardInput Normalize(CardInput input)
    {
        var number = new string((input.Number ?? string.Empty).Where(char.IsDigit).ToArray());
        if (number.Length is < 13 or > 19)
            throw new PaymentException(400, "card.number must be 13 to 19 digits.");
        if (string.IsNullOrWhiteSpace(input.Name) || input.Name.Length > 300)
            throw new PaymentException(400, "card.name is required (max 300 characters).");
        if (!Regex.IsMatch(input.SecurityCode ?? string.Empty, @"^\d{3,4}$"))
            throw new PaymentException(400, "card.securityCode must be 3 or 4 digits.");

        var expiry = (input.Expiry ?? string.Empty).Trim();
        string? normalized = null;
        if (Regex.IsMatch(expiry, @"^\d{4}-(0[1-9]|1[0-2])$")) normalized = expiry;
        else if (Regex.Match(expiry, @"^(0[1-9]|1[0-2])/(\d{2}|\d{4})$") is { Success: true } m)
            normalized = $"{(m.Groups[2].Value.Length == 2 ? "20" + m.Groups[2].Value : m.Groups[2].Value)}-{m.Groups[1].Value}";
        if (normalized is null)
            throw new PaymentException(400, "card.expiry must be YYYY-MM (or MM/YY).");

        if (input.BillingAddress is { } b && !Regex.IsMatch(b.CountryCode ?? string.Empty, @"^[A-Za-z]{2}$"))
            throw new PaymentException(400, "card.billingAddress.countryCode must be a 2-letter country code.");

        return new CardInput
        {
            Name = input.Name.Trim(),
            Number = number,
            Expiry = normalized,
            SecurityCode = input.SecurityCode,
            BillingAddress = input.BillingAddress is null ? null : new BillingAddressInput
            {
                AddressLine1 = input.BillingAddress.AddressLine1,
                AddressLine2 = input.BillingAddress.AddressLine2,
                AdminArea1 = input.BillingAddress.AdminArea1,
                AdminArea2 = input.BillingAddress.AdminArea2,
                PostalCode = input.BillingAddress.PostalCode,
                CountryCode = input.BillingAddress.CountryCode!.ToUpperInvariant(),
            },
        };
    }
}

/// <summary>
/// Saved cards, held in the PayPal vault. This app stores only the vault token id plus brand, last four digits and expiry.
/// </summary>
public class SavedCardService
{
    private readonly CatalogContext _db;
    private readonly IPayPalGateway _paypal;
    private readonly ILogger<SavedCardService> _logger;

    public SavedCardService(CatalogContext db, IPayPalGateway paypal, ILogger<SavedCardService> logger)
    {
        _db = db;
        _paypal = paypal;
        _logger = logger;
    }

    public async Task<SavedCardView> SaveAsync(string buyerId, CardInput input, CancellationToken ct)
    {
        var card = CardValidator.Normalize(input);
        var profile = await GetOrCreateProfileAsync(buyerId, ct);

        // Deterministic request id: a double-click (same card, same number of cards already saved) maps to one PayPal token;
        // a re-save after deleting gets a new id because the count has grown.
        var count = await _db.SavedPaymentMethods.CountAsync(m => m.BuyerId == buyerId, ct);
        var requestId = "pm-" + Hash($"{buyerId}|{card.Number}|{card.Expiry}|{count}|{profile.RequestNonce}|{profile.SaveAttempt}")[..40];

        try
        {
            var vaulted = await _paypal.CreateVaultedCardAsync(requestId, profile.PayPalCustomerId, profile.MerchantCustomerId, card, ct);
            if (vaulted.VerificationStatus == "FAILED")
            {
                await TryDeleteQuietlyAsync(vaulted.Id, ct);
                throw new PaymentException(422, "PayPal could not verify this card.");
            }
            if (profile.PayPalCustomerId is null && vaulted.CustomerId is not null)
            {
                profile.PayPalCustomerId = vaulted.CustomerId;
                await _db.SaveChangesAsync(ct);
            }

            var existing = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.PaymentMethodId == vaulted.Id, ct);
            if (existing is null)
            {
                existing = new SavedPaymentMethod
                {
                    PaymentMethodId = vaulted.Id,
                    BuyerId = buyerId,
                    Brand = vaulted.Brand,
                    Last4 = vaulted.Last4 ?? card.Number![^4..],
                    Expiry = vaulted.Expiry ?? card.Expiry,
                    CreatedAt = DateTimeOffset.UtcNow,
                };
                _db.SavedPaymentMethods.Add(existing);
                await _db.SaveChangesAsync(ct);
            }
            else if (existing.BuyerId != buyerId)
            {
                throw new PaymentException(502, "PayPal returned a token that belongs to another shopper.");
            }
            _logger.LogInformation("Saved payment method {PaymentMethodId}", existing.PaymentMethodId);
            return ToView(existing);
        }
        catch (PayPalException ex)
        {
            if (ex.ServerError)
            {
                profile.SaveAttempt++;   // PayPal may have cached its 5xx against the request id
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            throw PaymentService.Map(ex);
        }
    }

    /// <summary>
    /// The caller's saved cards. The app's own table is authoritative: PayPal's vault listing is eventually consistent
    /// (a card saved a moment ago may be missing from it), so it is not used to filter.
    /// </summary>
    public async Task<SavedCardList> ListAsync(string buyerId, CancellationToken ct)
    {
        var rows = await _db.SavedPaymentMethods.AsNoTracking().Where(m => m.BuyerId == buyerId && !m.Deleted).OrderBy(m => m.CreatedAt).ToListAsync(ct);
        return new SavedCardList { PaymentMethods = rows.Select(ToView).ToList() };
    }

    /// <summary>The caller's own, non-deleted saved card; otherwise a 422 that does not reveal other shoppers' cards. PayPal rejects a token it no longer holds.</summary>
    public async Task<string> RequireUsableAsync(string buyerId, string paymentMethodId, CancellationToken ct)
    {
        var row = await _db.SavedPaymentMethods.AsNoTracking().FirstOrDefaultAsync(m => m.PaymentMethodId == paymentMethodId && m.BuyerId == buyerId && !m.Deleted, ct);
        if (row is null)
            throw new PaymentException(422, "paymentMethodId is not one of your saved cards.");
        return row.PaymentMethodId;
    }
    public async Task DeleteAsync(string buyerId, string paymentMethodId, CancellationToken ct)
    {
        var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.PaymentMethodId == paymentMethodId && m.BuyerId == buyerId && !m.Deleted, ct);
        if (row is null)
            throw new PaymentException(404, "Saved card not found.");   // also what another shopper's card id looks like
        try
        {
            await _paypal.DeleteVaultedCardAsync(row.PaymentMethodId, ct);
        }
        catch (PayPalException ex) when (ex.HttpStatus == 404)
        {
            // already gone at PayPal
        }
        catch (PayPalException ex)
        {
            throw PaymentService.Map(ex);
        }
        row.Deleted = true;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Deleted payment method {PaymentMethodId}", paymentMethodId);
    }

    private async Task TryDeleteQuietlyAsync(string tokenId, CancellationToken ct)
    {
        try { await _paypal.DeleteVaultedCardAsync(tokenId, ct); }
        catch (PayPalException ex) { _logger.LogWarning("Could not clean up unverified vault token: {Message}", ex.Message); }
    }

    private async Task<UserPaymentProfile> GetOrCreateProfileAsync(string buyerId, CancellationToken ct)
    {
        var profile = await _db.UserPaymentProfiles.FirstOrDefaultAsync(p => p.BuyerId == buyerId, ct);
        if (profile is not null)
            return profile;
        // Primary key on BuyerId: two first-time requests cannot create two PayPal customers.
        profile = new UserPaymentProfile { BuyerId = buyerId, MerchantCustomerId = "eshop-" + Hash(buyerId)[..32] };
        _db.UserPaymentProfiles.Add(profile);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (PaymentService.IsDuplicateKey(ex))
        {
            _db.ChangeTracker.Clear();
            profile = await _db.UserPaymentProfiles.FirstAsync(p => p.BuyerId == buyerId, ct);
        }
        return profile;
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static SavedCardView ToView(SavedPaymentMethod m)
    {
        var brand = string.IsNullOrEmpty(m.Brand) ? "Card" : char.ToUpperInvariant(m.Brand[0]) + m.Brand[1..].ToLowerInvariant();
        return new SavedCardView
        {
            PaymentMethodId = m.PaymentMethodId,
            Brand = m.Brand,
            Last4 = m.Last4,
            Expiry = m.Expiry,
            Description = $"{brand} ending {m.Last4}{(m.Expiry is null ? "" : ", expires " + m.Expiry)}",
        };
    }
}
