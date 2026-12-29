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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayPalServerSdk.Models;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>Vault a card at PayPal and remember only who owns the token plus a safe description of it.</summary>
public class SavedCardService
{
    public const int MaxCardsPerOwner = 20;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);

    private readonly CatalogContext _db;
    private readonly PayPalApi _api;
    private readonly KeyedLock _locks;
    private readonly PayPalOptions _options;
    private readonly ILogger<SavedCardService> _log;

    public SavedCardService(CatalogContext db, PayPalApi api, KeyedLock locks, IOptions<PayPalOptions> options, ILogger<SavedCardService> log)
    {
        _db = db; _api = api; _locks = locks; _options = options.Value; _log = log;
    }

    public async Task<PaymentMethodView> SaveAsync(string ownerId, CardInput card)
    {
        var v = CardValidator.Validate(card);
        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;
        using var _ = await _locks.AcquireAsync("pm:" + ownerId, ct);

        if (await _db.SavedPaymentMethods.CountAsync(m => m.OwnerId == ownerId, ct) >= MaxCardsPerOwner)
            throw new PaymentException(PaymentErrorKind.Conflict, $"At most {MaxCardsPerOwner} cards can be saved; remove one first.");

        // the same card saved twice is one saved card (this also absorbs a double click)
        var dup = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.OwnerId == ownerId && m.Last4 == v.Number.Substring(v.Number.Length - 4) && m.Expiry == v.Expiry, ct);
        if (dup is not null) return ToView(dup);

        var link = await _db.PayPalCustomerLinks.FirstOrDefaultAsync(c => c.OwnerId == ownerId, ct);
        var customer = link is null
            ? new Customer { MerchantCustomerId = MerchantCustomerId(ownerId) }
            : new Customer { Id = link.PayPalCustomerId };

        var body = new PaymentTokenRequest
        {
            Customer = customer,
            PaymentSource = new PaymentTokenRequestPaymentSource
            {
                Card = new PaymentTokenRequestCard
                {
                    Name = v.Name, Number = v.Number, Expiry = v.Expiry, SecurityCode = v.SecurityCode,
                    BillingAddress = CardValidator.ToAddress(card.BillingAddress)
                }
            }
        };
        // The key is derived (keyed hash) from owner + card so a double click converges on one vault token
        // without the card number ever being stored; PayPal replays the same token for the same key (3 h).
        var requestId = "eshop-pm-" + KeyedHash(ownerId + "|" + v.Number + "|" + v.Expiry + "|" + (link?.SaveCount ?? 0));

        PaymentTokenResponse token;
        try { token = await _api.CreatePaymentToken(requestId, body, ct); }
        catch (PayPalCallException ex) when (ex.OutcomeUnknown)
        {
            _log.LogWarning("CreatePaymentToken outcome unknown; re-sending under the same key");
            try { token = await _api.CreatePaymentToken(requestId, body, ct); }
            catch (PayPalCallException ex2) { throw PaymentErrors.From(ex2); }
        }
        catch (PayPalCallException ex) when (ex.HttpStatus == 422 && link is not null)
        {
            // PayPal refuses to vault an identical card twice for one customer. If it already holds that card for this
            // owner's customer (e.g. we crashed after PayPal answered but before we recorded it), adopt that token.
            var held = (await SafeList(link.PayPalCustomerId, ct)).FirstOrDefault(t =>
                t.PaymentSource?.Card?.LastDigits == v.Number[^4..] && t.PaymentSource?.Card?.Expiry == v.Expiry
                && !_db.SavedPaymentMethods.Any(m => m.VaultTokenId == t.Id));
            if (held is null) throw PaymentErrors.From(ex);
            token = held;
        }
        catch (PayPalCallException ex) { throw PaymentErrors.From(ex); }

        if (string.IsNullOrEmpty(token.Id) || string.IsNullOrEmpty(token.Customer?.Id ?? link?.PayPalCustomerId))
            throw new PaymentException(PaymentErrorKind.UpstreamFailure, "PayPal did not return a saved card identifier.");

        var existing = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.VaultTokenId == token.Id, ct);
        if (existing is not null)
        {
            if (existing.OwnerId != ownerId) throw new PaymentException(PaymentErrorKind.Conflict, "Card could not be saved.");
            return ToView(existing);
        }

        if (link is null)
        {
            link = new PayPalCustomerLink { OwnerId = ownerId, PayPalCustomerId = token.Customer!.Id! };
            _db.PayPalCustomerLinks.Add(link);
        }
        link.SaveCount++;
        var entry = token.PaymentSource?.Card;
        var row = new SavedPaymentMethod
        {
            OwnerId = ownerId, VaultTokenId = token.Id!, PayPalCustomerId = token.Customer?.Id ?? link!.PayPalCustomerId,
            Brand = entry?.Brand?.Value ?? CardValidator.GuessBrand(v.Number),
            Last4 = entry?.LastDigits ?? v.Number[^4..],
            Expiry = entry?.Expiry ?? v.Expiry
        };
        _db.SavedPaymentMethods.Add(row);
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Saved card {PaymentMethodId} for an owner (brand {Brand}, last4 {Last4})", row.VaultTokenId, row.Brand, row.Last4);
        return ToView(row);
    }

    public async Task<PaymentMethodList> ListAsync(string ownerId, CancellationToken ct = default)
    {
        var rows = await _db.SavedPaymentMethods.AsNoTracking().Where(m => m.OwnerId == ownerId)
            .OrderBy(m => m.Id).ToListAsync(ct);
        return new PaymentMethodList(rows.Select(ToView).ToList());
    }

    public async Task DeleteAsync(string ownerId, string paymentMethodId)
    {
        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;
        using var _ = await _locks.AcquireAsync("pm:" + ownerId, ct);
        var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.OwnerId == ownerId && m.VaultTokenId == paymentMethodId, ct);
        if (row is null) throw new PaymentException(PaymentErrorKind.NotFound, "Saved card not found.");
        try { await _api.DeletePaymentToken(row.VaultTokenId, ct); }
        catch (PayPalCallException ex) when (ex.HttpStatus == 404) { /* already gone at PayPal: that is the goal */ }
        catch (PayPalCallException ex) { throw PaymentErrors.From(ex); }
        _db.SavedPaymentMethods.Remove(row);
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Deleted saved card {PaymentMethodId}", paymentMethodId);
    }

    /// <summary>
    /// Invariant: a vault id used to pay must be one this application offers the caller. Ownership comes from the
    /// persisted row (never a request value); PayPal confirms the token still exists under the same customer.
    /// </summary>
    public async Task<SavedPaymentMethod> ResolveForPaymentAsync(string ownerId, string paymentMethodId, CancellationToken ct)
    {
        var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.OwnerId == ownerId && m.VaultTokenId == paymentMethodId, ct);
        if (row is null) throw new PaymentException(PaymentErrorKind.NotFound, "Saved card not found.");
        try
        {
            var token = await _api.GetPaymentToken(row.VaultTokenId, ct);
            if (token.Customer?.Id is { } cid && cid != row.PayPalCustomerId)
                throw new PaymentException(PaymentErrorKind.NotFound, "Saved card not found.");
        }
        catch (PayPalCallException ex) when (ex.HttpStatus == 404)
        {
            _db.SavedPaymentMethods.Remove(row);
            await _db.SaveChangesAsync(ct);
            throw new PaymentException(PaymentErrorKind.NotFound, "Saved card not found.");
        }
        catch (PayPalCallException ex) { throw PaymentErrors.From(ex); }
        return row;
    }

    private async Task<IReadOnlyList<PaymentTokenResponse>> SafeList(string customerId, CancellationToken ct)
    {
        try { return await _api.ListCustomerPaymentTokens(customerId, ct); }
        catch (PayPalCallException ex) { throw PaymentErrors.From(ex); }
    }

    private string MerchantCustomerId(string ownerId) => "eshop-" + KeyedHash(ownerId)[..24];

    private string KeyedHash(string value)
    {
        using var h = new HMACSHA256(Encoding.UTF8.GetBytes(_options.ClientSecret ?? "eshop"));
        return Convert.ToHexString(h.ComputeHash(Encoding.UTF8.GetBytes(value))).ToLowerInvariant()[..40];
    }

    private static PaymentMethodView ToView(SavedPaymentMethod m) =>
        new(m.VaultTokenId, m.Brand, m.Last4, m.Expiry,
            $"{Brand(m.Brand)} ending in {m.Last4}" + (m.Expiry is null ? "" : $", expires {m.Expiry}"), m.CreatedAt);

    private static string Brand(string? b) => string.IsNullOrEmpty(b) ? "Card" : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(b.ToLowerInvariant().Replace('_', ' '));
}
