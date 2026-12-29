using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Saved cards: PayPal vaults them; this app keeps only the token id, owner and a safe description.</summary>
public class PaymentMethodService
{
    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly Converge _converge;
    private readonly ILogger<PaymentMethodService> _log;

    public PaymentMethodService(CatalogContext db, PayPalGateway paypal, Converge converge, ILogger<PaymentMethodService> log)
    {
        _db = db; _paypal = paypal; _converge = converge; _log = log;
    }

    /// <summary>A stable, PayPal-acceptable (at most 22 chars, [0-9a-zA-Z_-]) customer id for one shopper; never the username itself.</summary>
    internal static string CustomerIdFor(string user)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(user.ToLowerInvariant()));
        return "eshop_" + Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    public async Task<PaymentMethodDto> SaveAsync(string user, SavePaymentMethodRequest request)
    {
        if (request.Card is null) throw new PaymentProblem(422, "card_required", "card is required.");
        var digits = new string((request.Card.Number ?? "").Where(char.IsDigit).ToArray());
        if (digits.Length is < 12 or > 19) throw new PaymentProblem(422, "invalid_card", "Card number is invalid.");
        if (string.IsNullOrWhiteSpace(request.Card.SecurityCode)) throw new PaymentProblem(422, "invalid_card", "securityCode is required.");
        var expiry = PaymentService.NormalizeExpiry(request.Card.Expiry);
        var last4 = digits[^4..];
        var customerId = CustomerIdFor(user);
        var userHash = customerId["eshop_".Length..][..12];
        var key = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? null : request.IdempotencyKey.Trim();
        if (key is not null && (key.Length > 40 || !key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')))
            throw new PaymentProblem(422, "invalid_idempotency_key", "idempotencyKey must be up to 40 characters of A-Z a-z 0-9 _ -.");
        var requestId = $"vs-{userHash}-{key ?? Guid.NewGuid().ToString("N")}";

        var row = await _converge.Once($"vault-save-{customerId}-{last4}-{expiry}",
            () => FindSavedAsync(user, customerId, last4, expiry),
            () => WriteAsync(user, customerId, requestId, request.Card, digits, expiry, last4));
        return ToDto(row);
    }

    private async Task<SavedPaymentMethod?> FindSavedAsync(string user, string customerId, string last4, string expiry)
    {
        _db.ChangeTracker.Clear();
        var rows = await _db.SavedPaymentMethods.Where(m => m.OwnerId == user).ToListAsync();
        var same = rows.FirstOrDefault(m => m.LastDigits == last4 && m.Expiry == expiry);
        if (same is not null) return same;
        // A token PayPal holds that we never recorded (dropped response, restart): adopt it.
        try
        {
            var (tokens, _) = await _paypal.ListTokensAsync(customerId);
            var known = rows.Select(r => r.PayPalTokenId).ToHashSet();
            var found = tokens.FirstOrDefault(t => t.Id is not null && !known.Contains(t.Id)
                && t.PaymentSource?.Card?.LastDigits == last4 && t.PaymentSource.Card.Expiry == expiry);
            if (found is null) return null;
            return await InsertAsync(user, customerId, found, null);
        }
        catch (PayPalException)
        {
            return null; // a failed look-up only skips de-duplication; the write path reports real errors
        }
    }

    private async Task<SavedPaymentMethod> WriteAsync(string user, string customerId, string requestId, CardInput card, string digits, string expiry, string last4)
    {
        var setup = await _paypal.CreateSetupTokenAsync(requestId, customerId, new SetupTokenRequestCard
        {
            Name = card.Name,
            Number = digits,
            Expiry = expiry,
            SecurityCode = card.SecurityCode,
            BillingAddress = PaymentService.ToAddress(card.BillingAddress)
        });
        if (setup.Id is null) throw new PaymentProblem(502, "paypal_bad_response", "PayPal did not return a setup token.");
        if (setup.Status == PaymentTokenStatus.PayerActionRequired)
            throw new PaymentProblem(422, "payer_approval_required",
                "PayPal requires the shopper to approve saving this card in a browser. Browser approval is not supported by this API.");

        var token = await _paypal.CreatePaymentTokenAsync(requestId, customerId, setup.Id);
        if (token.Id is null) throw new PaymentProblem(502, "paypal_bad_response", "PayPal did not return a payment token.");
        var fallback = setup.PaymentSource?.Card;
        return await InsertAsync(user, customerId, token, fallback is null ? null : (fallback.Brand?.Value, fallback.LastDigits, fallback.Expiry));
    }

    private async Task<SavedPaymentMethod> InsertAsync(string user, string customerId, PaymentTokenResponse token, (string? Brand, string? Last, string? Expiry)? fallback)
    {
        var c = token.PaymentSource?.Card;
        var row = new SavedPaymentMethod
        {
            OwnerId = user,
            PayPalTokenId = token.Id!,
            CustomerId = token.Customer?.Id ?? customerId,
            Brand = c?.Brand?.Value ?? fallback?.Brand,
            LastDigits = c?.LastDigits ?? fallback?.Last,
            Expiry = c?.Expiry ?? fallback?.Expiry
        };
        _db.SavedPaymentMethods.Add(row);
        await _db.SaveChangesAsync();
        return row;
    }

    public async Task<(IReadOnlyList<PaymentMethodDto> Methods, bool Truncated)> ListAsync(string user)
    {
        var rows = await _db.SavedPaymentMethods.AsNoTracking().Where(m => m.OwnerId == user).OrderBy(m => m.Id).ToListAsync();
        var truncated = false;
        // Reconcile with the vault: a card removed at PayPal out of band must not be offered for payment.
        foreach (var customerId in rows.Select(r => r.CustomerId).Distinct().ToList())
        {
            try
            {
                var (tokens, cut) = await _paypal.ListTokensAsync(customerId);
                truncated |= cut;
                if (cut) continue;
                var live = tokens.Select(t => t.Id).ToHashSet();
                rows.RemoveAll(r => r.CustomerId == customerId && !live.Contains(r.PayPalTokenId));
            }
            catch (PayPalException ex)
            {
                _log.LogWarning("Could not reconcile saved cards with PayPal ({Status}); returning local list", ex.Status);
            }
        }
        return (rows.Select(ToDto).ToList(), truncated);
    }

    public async Task DeleteAsync(string user, string paymentMethodId)
    {
        var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.OwnerId == user && m.PayPalTokenId == paymentMethodId);
        if (row is null) throw new PaymentProblem(404, "payment_method_not_found", "Saved card not found.");
        try
        {
            await _paypal.DeletePaymentTokenAsync(row.PayPalTokenId);
        }
        catch (PayPalException ex) when (ex.Status == 404)
        {
            // already gone at PayPal: that is the outcome the caller asked for
        }
        _db.SavedPaymentMethods.Remove(row);
        await _db.SaveChangesAsync();
    }

    internal static PaymentMethodDto ToDto(SavedPaymentMethod m) => new(
        m.PayPalTokenId, m.Brand, m.LastDigits, m.Expiry,
        $"{m.Brand ?? "Card"} ending {m.LastDigits}{(m.Expiry is null ? "" : " (exp " + m.Expiry + ")")}");
}
