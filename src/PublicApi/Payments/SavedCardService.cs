using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record PaymentMethodView(Guid PaymentMethodId, string? Brand, string? Last4, string? Expiry, string Description, DateTimeOffset CreatedAt);

/// <summary>Saved cards: vaulted at PayPal (no browser), referenced locally by token id + a safe description only.</summary>
public class SavedCardService
{
    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly Converge _converge;
    private readonly PayPalOptions _options;
    private readonly ILogger<SavedCardService> _logger;

    public SavedCardService(CatalogContext db, PayPalGateway paypal, Converge converge, PayPalOptions options, ILogger<SavedCardService> logger)
    {
        _db = db;
        _paypal = paypal;
        _converge = converge;
        _options = options;
        _logger = logger;
    }

    /// <summary>Deterministic PayPal merchant customer id for a shopper (7-36 chars of [0-9a-zA-Z_-]).</summary>
    public static string CustomerIdFor(string buyerId) => "eshop-" + PaymentFormat.Hash("buyer:" + buyerId);

    public static PaymentMethodView ToView(SavedPaymentMethod m) =>
        new(m.Id, m.Brand, m.Last4, m.Expiry, PaymentFormat.Describe(m.Brand, m.Last4, m.Expiry), m.CreatedAt);

    public async Task<IReadOnlyList<PaymentMethodView>> ListAsync(string buyerId, CancellationToken ct)
    {
        var rows = await _db.SavedPaymentMethods.AsNoTracking()
            .Where(m => m.BuyerId == buyerId && !m.Deleted).ToListAsync(ct);
        return rows.OrderBy(m => m.CreatedAt).Select(ToView).ToList();
    }

    public Task<PaymentMethodView> SaveAsync(string buyerId, PaymentCard card, CancellationToken requestAborted)
    {
        card.Validate();
        return _converge.Exclusive($"vault:{buyerId}", async () =>
        {
            using var budget = PaymentBudget.ForWrite();
            var ct = budget.Token;
            var customerId = CustomerIdFor(buyerId);
            var fp = card.Fingerprint(_options.ClientSecret!);
            var saved = await Converge.Once<SavedPaymentMethod>(
                find: c => FindExistingAsync(buyerId, customerId, card, fp, c),
                write: c => VaultAsync(buyerId, customerId, card, fp, c),
                ct);
            return ToView(saved);
        }, requestAborted);
    }

    /// <summary>
    /// The card as this shopper already has it saved: first our own record, then PayPal's vault (a card vaulted by an earlier
    /// call whose answer was lost is adopted rather than vaulted twice, which PayPal refuses).
    /// </summary>
    private async Task<SavedPaymentMethod?> FindExistingAsync(string buyerId, string customerId, PaymentCard card, string fp, CancellationToken ct)
    {
        var local = await _db.SavedPaymentMethods.FirstOrDefaultAsync(
            m => m.BuyerId == buyerId && !m.Deleted && m.CardFingerprint == fp, ct);
        if (local is not null) return local;

        // The vault lists by PayPal's own customer id, which PayPal returned when this shopper's first card was vaulted.
        var paypalCustomerId = await _db.SavedPaymentMethods.Where(m => m.BuyerId == buyerId && m.PayPalCustomerId != null)
            .Select(m => m.PayPalCustomerId).FirstOrDefaultAsync(ct);
        if (paypalCustomerId is null) return null;   // nothing vaulted for this shopper yet (or the answer was lost: the request-id replay settles that)

        IReadOnlyList<PaymentTokenResponse> tokens;
        try { (tokens, _) = await _paypal.ListCustomerTokensAsync(paypalCustomerId, ct); }
        catch (PaymentException ex) when (ex.StatusCode is 400 or 404 or 422) { return null; }

        foreach (var t in tokens)
        {
            var c = t.PaymentSource?.Card;
            if (c is null || c.LastDigits != card.Last4 || c.Expiry != card.Expiry || t.Id is null) continue;
            var known = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.PayPalTokenId == t.Id, ct);
            if (known is not null)
            {
                if (known.BuyerId != buyerId) continue;   // never adopt another shopper's token
                if (known.Deleted) { known.Deleted = false; known.CardFingerprint = fp; await _db.SaveChangesAsync(ct); }
                return known;
            }
            var adopted = new SavedPaymentMethod
            {
                BuyerId = buyerId, PayPalTokenId = t.Id, PayPalCustomerId = t.Customer?.Id, Brand = c.Brand?.Value,
                Last4 = c.LastDigits, Expiry = c.Expiry, CardFingerprint = fp
            };
            _db.SavedPaymentMethods.Add(adopted);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Adopted an already-vaulted card: paymentMethodId={PaymentMethodId}", adopted.Id);
            return adopted;
        }
        return null;
    }

    private async Task<SavedPaymentMethod> VaultAsync(string buyerId, string customerId, PaymentCard card, string fp, CancellationToken ct)
    {
        var customerKey = PaymentFormat.Hash(customerId, 12);
        // Saving the same card again after it was deleted is a new intent; a repeat of one save (double click, dropped call) is not.
        var generation = await _db.SavedPaymentMethods.CountAsync(m => m.BuyerId == buyerId && m.CardFingerprint == fp && m.Deleted, ct);
        var setup = await Converge.WithReplay(() => _paypal.CreateSetupTokenAsync(new SetupTokenRequest
        {
            Customer = new Customer { MerchantCustomerId = customerId },
            PaymentSource = new SetupTokenRequestPaymentSource
            {
                Card = new SetupTokenRequestCard
                {
                    Name = card.CardholderName,
                    Number = card.NormalizedNumber,
                    Expiry = card.Expiry,
                    SecurityCode = card.SecurityCode
                }
            }
        }, PaymentFormat.RequestId($"eshop-st-{customerKey}-{fp}-{generation}"), ct));

        if (setup.Status is { } st && st == PaymentTokenStatus.PayerActionRequired)
            throw new PaymentException(422, "payer_action_required",
                "PayPal requires the shopper to approve this card in a browser, which this API does not support.");

        var token = await Converge.WithReplay(() => _paypal.CreatePaymentTokenAsync(new PaymentTokenRequest
        {
            Customer = new Customer { MerchantCustomerId = customerId },
            PaymentSource = new PaymentTokenRequestPaymentSource
            {
                Token = new VaultTokenRequest { Id = setup.Id!, Type = VaultTokenRequestType.SetupToken }
            }
        }, PaymentFormat.RequestId($"eshop-pt-{customerKey}-{fp}-{generation}"), ct));

        var tokenCard = token.PaymentSource?.Card;
        var method = new SavedPaymentMethod
        {
            BuyerId = buyerId,
            PayPalTokenId = token.Id!,
            PayPalCustomerId = token.Customer?.Id,
            Brand = tokenCard?.Brand?.Value ?? setup.PaymentSource?.Card?.Brand?.Value,
            Last4 = tokenCard?.LastDigits ?? card.Last4,
            Expiry = tokenCard?.Expiry ?? card.Expiry,
            CardFingerprint = fp
        };
        _db.SavedPaymentMethods.Add(method);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Saved card vaulted for a shopper: paymentMethodId={PaymentMethodId} vaultToken={Token}", method.Id, method.PayPalTokenId);
        return method;
    }

    public Task DeleteAsync(string buyerId, Guid paymentMethodId, CancellationToken requestAborted) =>
        _converge.Exclusive<bool>($"vault:{buyerId}", async () =>
        {
            using var budget = PaymentBudget.ForWrite();
            var ct = budget.Token;
            var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.Id == paymentMethodId && m.BuyerId == buyerId, ct)
                      ?? throw PaymentException.NotFound("Saved payment method");
            if (row.Deleted) return true;   // repeat of a completed delete

            try
            {
                await _paypal.DeletePaymentTokenAsync(row.PayPalTokenId, ct);
            }
            catch (PaymentException)
            {
                // Settle against PayPal's own record: a token that is already gone is a completed delete.
                if (!await TokenGoneAsync(row.PayPalTokenId, ct)) throw;
            }
            row.Deleted = true;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Saved card deleted: paymentMethodId={PaymentMethodId}", row.Id);
            return true;
        }, requestAborted);

    private async Task<bool> TokenGoneAsync(string tokenId, CancellationToken ct)
    {
        try { await _paypal.GetPaymentTokenAsync(tokenId, ct); return false; }
        catch (PaymentException ex) when (ex.StatusCode == 404) { return true; }
        catch (PaymentException) { return false; }
    }
}
