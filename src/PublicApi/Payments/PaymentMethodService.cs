using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayPalServerSdk.Models;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed class CardInput
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }

    // The card must never end up in a log line or exception text.
    public override string ToString() => "CardInput(redacted)";

    public void Validate()
    {
        var digits = (Number ?? "").Replace(" ", "").Replace("-", "");
        if (digits.Length is < 13 or > 19 || !digits.All(char.IsDigit))
            throw PaymentException.Invalid("card.number must be 13-19 digits.");
        if (!DateTime.TryParseExact(Expiry, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var exp))
            throw PaymentException.Invalid("card.expiry must be formatted YYYY-MM.");
        var firstOfNext = new DateTime(exp.Year, exp.Month, 1).AddMonths(1);
        if (firstOfNext <= DateTime.UtcNow) throw PaymentException.Invalid("card.expiry is in the past.");
        if (string.IsNullOrEmpty(SecurityCode) || SecurityCode.Length is < 3 or > 4 || !SecurityCode.All(char.IsDigit))
            throw PaymentException.Invalid("card.securityCode must be 3-4 digits.");
        if (string.IsNullOrWhiteSpace(Name)) throw PaymentException.Invalid("card.name is required.");
        Number = digits;
    }

    public PayPalServerSdk.Models.Address? ToAddress() => BillingAddress is null ? null : new PayPalServerSdk.Models.Address
    {
        AddressLine1 = BillingAddress.Line1,
        AdminArea2 = BillingAddress.City,
        AdminArea1 = BillingAddress.State,
        PostalCode = BillingAddress.PostalCode,
        CountryCode = BillingAddress.CountryCode ?? "US"
    };
}

public sealed class BillingAddressInput
{
    public string? Line1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

public sealed record PaymentMethodView(string PaymentMethodId, string? Brand, string? Last4, string? Expiry, string? Description, DateTimeOffset CreatedAt);

public sealed class PaymentMethodService
{
    private readonly CatalogContext _db;
    private readonly PayPalGateway _gateway;
    private readonly PayPalSettings _settings;
    private readonly KeyedLocks _locks;
    private readonly ILogger<PaymentMethodService> _log;

    public PaymentMethodService(CatalogContext db, PayPalGateway gateway, IOptions<PayPalSettings> settings, KeyedLocks locks,
        ILogger<PaymentMethodService> log)
    {
        _db = db; _gateway = gateway; _settings = settings.Value; _locks = locks; _log = log;
    }

    /// <summary>Opaque, stable PayPal vault customer id for a shopper (7-36 chars of [0-9a-z]); the shopper's name never leaves the app.</summary>
    public string VaultCustomerId(string buyer) => "u" + Hmac("vault-customer:" + buyer.ToLowerInvariant())[..31];

    internal string Hmac(string data)
    {
        using var h = new HMACSHA256(Encoding.UTF8.GetBytes(_settings.ClientSecret));
        return Convert.ToHexString(h.ComputeHash(Encoding.UTF8.GetBytes(data))).ToLowerInvariant();
    }

    public static PaymentMethodView ToView(SavedPaymentMethod m) => new(m.PaymentMethodId, m.Brand, m.Last4, m.Expiry,
        $"{m.Brand ?? "Card"} ending {m.Last4}, expires {m.Expiry}", m.CreatedAt);

    public async Task<IReadOnlyList<PaymentMethodView>> ListAsync(string buyer, CancellationToken ct) =>
        (await _db.SavedPaymentMethods.AsNoTracking()
            .Where(m => m.BuyerId == buyer && m.DeletedAt == null).OrderBy(m => m.CreatedAt).ToListAsync(ct))
        .Select(ToView).ToList();

    public async Task<PaymentMethodView> SaveAsync(string buyer, CardInput card, CancellationToken ct)
    {
        card.Validate();
        var customer = VaultCustomerId(buyer);
        var last4 = card.Number![^4..];
        var fingerprint = Hmac($"card:{customer}|{card.Number}|{card.Expiry}");

        using var turn = await _locks.AcquireAsync("pm:" + customer + ":" + fingerprint[..16], ct);

        // find: the same card already vaulted for this shopper is the success (double-click, dropped call, retry).
        var existing = await FindVaulted(buyer, customer, last4, card.Expiry!, ct);
        if (existing is not null) return ToView(existing);

        // a card saved, deleted and saved again must not replay the deleted token under the old request id
        var generation = await _db.SavedPaymentMethods.CountAsync(m => m.VaultCustomerId == customer && m.DeletedAt != null && m.Last4 == last4 && m.Expiry == card.Expiry, ct);
        var requestId = $"eshop-pm-{fingerprint[..40]}-g{generation}";
        var tokenCard = new PaymentTokenRequestCard
        {
            Name = card.Name, Number = card.Number, Expiry = card.Expiry, SecurityCode = card.SecurityCode,
            BillingAddress = card.ToAddress()
        };

        PaymentTokenResponse token;
        try
        {
            token = await _gateway.CreatePaymentToken(requestId, customer, tokenCard);
        }
        catch (PaymentException ex) when (ex.WarrantsFind)
        {
            var landed = await FindVaulted(buyer, customer, last4, card.Expiry!, ct);
            if (landed is not null) return ToView(landed);
            throw;
        }

        var known = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.PaymentMethodId == token.Id, ct);
        if (known is not null)
        {
            // PayPal replayed the token for this request id (a repeat): it is the same card, the same owner
            if (known.BuyerId != buyer) throw new PaymentException(409, "This card could not be saved.", code: "PAYMENT_METHOD_CONFLICT");
            if (known.DeletedAt is null) return ToView(known);
            known.DeletedAt = null; // re-saved after a delete that PayPal replayed
            await _db.SaveChangesAsync(ct);
            return ToView(known);
        }
        var entity = Persist(buyer, customer, token, card, last4);
        _db.SavedPaymentMethods.Add(entity);
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Saved payment method {PaymentMethodId} for a shopper", entity.PaymentMethodId);
        return ToView(entity);
    }

    private static SavedPaymentMethod Persist(string buyer, string customer, PaymentTokenResponse token, CardInput? card, string last4)
    {
        var c = token.PaymentSource?.Card;
        return new SavedPaymentMethod
        {
            PaymentMethodId = token.Id!,
            BuyerId = buyer,
            VaultCustomerId = customer,
            PayPalCustomerId = token.Customer?.Id,
            Brand = c?.Brand?.Value ?? "Card",
            Last4 = c?.LastDigits ?? last4,
            Expiry = c?.Expiry ?? card?.Expiry,
            NameOnCard = c?.Name ?? card?.Name,
            CreatedAt = DateTimeOffset.UtcNow
        };
    }

    /// <summary>Looks in PayPal's own vault for this shopper's card (matched by last four + expiry) and makes sure the app has its ownership row.</summary>
    private async Task<SavedPaymentMethod?> FindVaulted(string buyer, string customer, string last4, string expiry, CancellationToken ct)
    {
        IReadOnlyList<PaymentTokenResponse> tokens;
        var paypalCustomer = await _db.SavedPaymentMethods.Where(m => m.VaultCustomerId == customer && m.PayPalCustomerId != null).Select(m => m.PayPalCustomerId).FirstOrDefaultAsync(ct);
        if (paypalCustomer is null) return null; // nothing was ever vaulted for this shopper
        try { tokens = await _gateway.ListPaymentTokens(paypalCustomer); }
        catch (PaymentException ex) when (ex.WarrantsFind) { _log.LogWarning("Vault list failed during find: {Message}", ex.Message); return null; }
        var match = tokens.FirstOrDefault(t => t.Id is not null && t.PaymentSource?.Card?.LastDigits == last4 && t.PaymentSource.Card.Expiry == expiry);
        if (match is null) return null;
        var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.PaymentMethodId == match.Id, ct);
        if (row is not null) return row.BuyerId == buyer && row.DeletedAt == null ? row : null;
        row = Persist(buyer, customer, match, null, last4);
        _db.SavedPaymentMethods.Add(row);
        await _db.SaveChangesAsync(ct);
        return row;
    }

    /// <summary>
    /// The saved card the caller may pay with: it must be theirs, not deleted, and PayPal's own list for that shopper
    /// must still hold it (existence of a token alone would not prove it is this shopper's).
    /// </summary>
    public async Task<SavedPaymentMethod> RequireUsableAsync(string buyer, string paymentMethodId, CancellationToken ct)
    {
        var row = await _db.SavedPaymentMethods.AsNoTracking()
            .FirstOrDefaultAsync(m => m.PaymentMethodId == paymentMethodId && m.BuyerId == buyer && m.DeletedAt == null, ct)
            ?? throw PaymentException.NotFound("Saved payment method");
        var tokens = row.PayPalCustomerId is null ? Array.Empty<PaymentTokenResponse>() : await _gateway.ListPaymentTokens(row.PayPalCustomerId);
        if (tokens.All(t => t.Id != paymentMethodId))
            throw new PaymentException(422, "The saved payment method is no longer available at the payment provider.", FailureKind.Request, "PAYMENT_METHOD_UNAVAILABLE");
        return row;
    }

    public async Task DeleteAsync(string buyer, string paymentMethodId, CancellationToken ct)
    {
        using var turn = await _locks.AcquireAsync("pm-del:" + paymentMethodId, ct);
        var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.PaymentMethodId == paymentMethodId && m.BuyerId == buyer, ct)
            ?? throw PaymentException.NotFound("Saved payment method");
        if (row.DeletedAt is not null) return; // already deleted: the success
        try
        {
            await _gateway.DeletePaymentToken(paymentMethodId);
        }
        catch (PaymentException ex) when (ex.ProviderStatus == 404)
        {
            // already gone at PayPal: that is what the caller asked for
        }
        catch (PaymentException ex) when (ex.WarrantsFind)
        {
            var tokens = row.PayPalCustomerId is null ? Array.Empty<PaymentTokenResponse>() : await _gateway.ListPaymentTokens(row.PayPalCustomerId);
            if (tokens.Any(t => t.Id == paymentMethodId)) throw;
        }
        row.DeletedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Deleted payment method {PaymentMethodId}", paymentMethodId);
    }
}
