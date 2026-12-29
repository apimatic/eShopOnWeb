using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PaymentMethodService
{
    private static readonly Regex ExpiryRx = new(@"^\d{4}-(0[1-9]|1[0-2])$", RegexOptions.Compiled);
    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly KeyedTurns _turns;
    private readonly ILogger<PaymentMethodService> _log;

    public PaymentMethodService(CatalogContext db, PayPalGateway paypal, KeyedTurns turns, ILogger<PaymentMethodService> log)
    {
        _db = db; _paypal = paypal; _turns = turns; _log = log;
    }

    public static void ValidateCard(CardInput? card)
    {
        if (card is null) throw new PaymentException(400, "card_required", "Card details are required.");
        var digits = new string((card.Number ?? "").Where(char.IsDigit).ToArray());
        if (digits.Length is < 12 or > 19) throw new PaymentException(400, "invalid_card", "The card number is not valid.");
        card.Number = digits;
        if (string.IsNullOrWhiteSpace(card.Expiry) || !ExpiryRx.IsMatch(card.Expiry.Trim()))
            throw new PaymentException(400, "invalid_card", "The expiry must be given as YYYY-MM.");
        card.Expiry = card.Expiry.Trim();
        if (string.IsNullOrWhiteSpace(card.SecurityCode) || !Regex.IsMatch(card.SecurityCode.Trim(), @"^\d{3,4}$"))
            throw new PaymentException(400, "invalid_card", "The security code is not valid.");
        card.SecurityCode = card.SecurityCode.Trim();
        if (string.IsNullOrWhiteSpace(card.CardholderName))
            throw new PaymentException(400, "invalid_card", "The cardholder name is required.");
        if (card.BillingAddress is { } b && !string.IsNullOrWhiteSpace(b.CountryCode) && b.CountryCode.Trim().Length != 2)
            throw new PaymentException(400, "invalid_card", "billingAddress.countryCode must be a two-letter code.");
    }

    private static string Describe(string brand, string last4) => $"{brand} ending in {last4}";

    private static PaymentMethodView View(SavedPaymentMethod m) =>
        new(m.Id, m.Brand, m.Last4, m.Expiry, Describe(m.Brand, m.Last4), m.CreatedAt);

    private static string MerchantCustomerId(string user) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("eshop-user:" + user.ToLowerInvariant())))[..32];

    public async Task<PaymentMethodView> Save(string user, CardInput? card, CancellationToken ct)
    {
        ValidateCard(card);
        var last4Sent = card!.Number![^4..];
        var expirySent = card.Expiry;

        var setup = await Translate(() => _paypal.CreateSetupToken(card, MerchantCustomerId(user), Guid.NewGuid().ToString("N"), ct));
        if (string.IsNullOrEmpty(setup.Id))
            throw new PaymentException(502, "paypal_unexpected_response", "PayPal did not return a setup token.");
        if (setup.Status == PaymentTokenStatus.PayerActionRequired ||
            (setup.Links ?? []).Any(l => l.Rel.Contains("payer-action", StringComparison.OrdinalIgnoreCase) || l.Rel.Equals("approve", StringComparison.OrdinalIgnoreCase)))
            throw new PaymentException(409, "payer_action_required",
                "PayPal requires the shopper to approve this card in a browser (e.g. 3-D Secure); that round-trip is not supported.");

        PaymentTokenResponse token;
        try
        {
            token = await _paypal.CreatePaymentToken(setup.Id, Guid.NewGuid().ToString("N"), ct);
        }
        catch (PayPalException ex) when (ex.OutcomeUnknown)
        {
            // the write may have landed: look for the token we would have created
            token = await FindToken(setup.Customer?.Id, last4Sent, expirySent, ct)
                ?? throw new PaymentException(502, "outcome_unknown", "PayPal did not answer; it is unknown whether the card was saved. Check GET /api/payment-methods before retrying.", ex);
        }
        catch (PayPalException ex) { throw Map(ex); }

        if (string.IsNullOrEmpty(token.Id))
            throw new PaymentException(502, "paypal_unexpected_response", "PayPal did not return a payment token.");

        var c = token.PaymentSource?.Card;
        var row = new SavedPaymentMethod
        {
            OwnerUserName = user,
            VaultId = token.Id,
            PayPalCustomerId = token.Customer?.Id ?? setup.Customer?.Id,
            Brand = c?.Brand?.Value ?? setup.PaymentSource?.Card?.Brand?.Value ?? "CARD",
            Last4 = c?.LastDigits ?? setup.PaymentSource?.Card?.LastDigits ?? last4Sent,
            Expiry = c?.Expiry ?? setup.PaymentSource?.Card?.Expiry ?? expirySent,
        };
        try
        {
            _db.SavedPaymentMethods.Add(row);
            await _db.SaveChangesAsync(ct);
        }
        catch
        {
            // do not leave an orphaned vault token behind
            try { await _paypal.DeletePaymentToken(token.Id, CancellationToken.None); } catch (Exception e) { _log.LogError(e, "Could not clean up vault token after DB failure"); }
            throw;
        }
        _log.LogInformation("Saved payment method {PaymentMethodId} (vault {VaultId}) for a shopper", row.Id, row.VaultId);
        return View(row);
    }

    private async Task<PaymentTokenResponse?> FindToken(string? customerId, string last4, string? expiry, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(customerId)) return null;
        try
        {
            var (tokens, complete) = await _paypal.ListCustomerTokens(customerId, ct);
            var known = (await _db.SavedPaymentMethods.Select(m => m.VaultId).ToListAsync(ct)).ToHashSet();
            var hits = tokens.Where(t => t.Id is not null && !known.Contains(t.Id)
                && t.PaymentSource?.Card?.LastDigits == last4 && (expiry is null || t.PaymentSource.Card.Expiry == expiry)).ToList();
            return hits.Count == 1 ? hits[0] : null;
        }
        catch (PayPalException) { return null; }
    }

    public async Task<List<PaymentMethodView>> List(string user, CancellationToken ct) =>
        (await _db.SavedPaymentMethods.Where(m => m.OwnerUserName == user && m.DeletedAt == null).OrderBy(m => m.Id).ToListAsync(ct))
        .Select(View).ToList();

    /// <summary>The caller's active saved card, or null (not theirs, unknown, or deleted).</summary>
    public Task<SavedPaymentMethod?> FindActive(string user, int id, CancellationToken ct) =>
        _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.Id == id && m.OwnerUserName == user && m.DeletedAt == null, ct);

    public async Task Delete(string user, int id, CancellationToken ct)
    {
        await _turns.Take($"pm-{user}-{id}", async () =>
        {
            var m = await _db.SavedPaymentMethods.FirstOrDefaultAsync(x => x.Id == id && x.OwnerUserName == user, ct)
                ?? throw new PaymentException(404, "not_found", "Saved card not found.");
            if (m.DeletedAt is not null) return true; // already gone: same answer
            try
            {
                await _paypal.DeletePaymentToken(m.VaultId, ct);
            }
            catch (PayPalException ex)
            {
                // a 404, or a read that shows the token is gone, means the delete took effect
                var gone = ex.HttpStatus == 404;
                if (!gone && (ex.OutcomeUnknown || ex.HttpStatus is >= 500))
                {
                    try { gone = await _paypal.GetPaymentToken(m.VaultId, ct) is null; } catch (PayPalException) { }
                }
                if (!gone) throw Map(ex);
            }
            m.DeletedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
            _log.LogInformation("Deleted payment method {PaymentMethodId}", m.Id);
            return true;
        }, ct);
    }

    internal static PaymentException Map(PayPalException ex) =>
        new(ex.CallerStatus, ex.OutcomeUnknown ? "outcome_unknown" : "paypal_error",
            ex.OutcomeUnknown ? $"{ex.Message} The outcome is unknown." : ex.Message + (ex.DebugId is null ? "" : $" (PayPal debug id {ex.DebugId})"), ex);

    private static async Task<T> Translate<T>(Func<Task<T>> f)
    {
        try { return await f(); }
        catch (PayPalException ex) { throw Map(ex); }
    }
}
