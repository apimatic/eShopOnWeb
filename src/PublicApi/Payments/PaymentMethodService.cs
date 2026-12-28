using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using Sdk = PayPalServerSdk.Models;
using SdkEnums = PayPalServerSdk.Models.Enums;
using VaultReq = PayPalServerSdk.Requests.Vault;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class CardValidation
{
    private static readonly Regex ExpiryPattern = new(@"^\d{4}-(0[1-9]|1[0-2])$", RegexOptions.Compiled);

    public static string Digits(string? number) => new((number ?? string.Empty).Where(char.IsDigit).ToArray());

    /// <summary>Validates shape only. Messages never echo any card value.</summary>
    public static CardDto Validate(CardDto card)
    {
        var digits = Digits(card.Number);
        if (digits.Length is < 12 or > 19 || !Luhn(digits)) throw new PaymentException(400, "card.number is not a valid card number.");
        if (card.Expiry == null || !ExpiryPattern.IsMatch(card.Expiry)) throw new PaymentException(400, "card.expiry must be formatted YYYY-MM.");
        var year = int.Parse(card.Expiry[..4]); var month = int.Parse(card.Expiry[5..]);
        var now = DateTime.UtcNow;
        if (year < now.Year || (year == now.Year && month < now.Month)) throw new PaymentException(400, "The card has expired.");
        if (!string.IsNullOrEmpty(card.SecurityCode) && !Regex.IsMatch(card.SecurityCode, @"^\d{3,4}$"))
            throw new PaymentException(400, "card.securityCode must be 3 or 4 digits.");
        if (card.BillingAddress != null && (string.IsNullOrWhiteSpace(card.BillingAddress.CountryCode) || card.BillingAddress.CountryCode.Trim().Length != 2))
            throw new PaymentException(400, "card.billingAddress.countryCode must be a 2-letter country code.");
        return card;
    }

    public static Sdk.Address? ToSdk(BillingAddressDto? a) => a == null ? null : new Sdk.Address
    {
        AddressLine1 = a.AddressLine1, AddressLine2 = a.AddressLine2, AdminArea2 = a.City, AdminArea1 = a.State,
        PostalCode = a.PostalCode, CountryCode = a.CountryCode!.Trim().ToUpperInvariant()
    };

    private static bool Luhn(string digits)
    {
        var sum = 0; var alt = false;
        for (var i = digits.Length - 1; i >= 0; i--)
        {
            var n = digits[i] - '0';
            if (alt) { n *= 2; if (n > 9) n -= 9; }
            sum += n; alt = !alt;
        }
        return sum % 10 == 0;
    }
}

/// <summary>Saved cards: vaulted at PayPal; this app keeps only the vault token id and a safe description.</summary>
public class PaymentMethodService
{
    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _client;
    private readonly PayPalRunner _paypal;
    private readonly KeyedTurns _turns;
    private readonly ILogger<PaymentMethodService> _log;

    public PaymentMethodService(CatalogContext db, PayPalServerSdkClient client, PayPalRunner paypal, KeyedTurns turns, ILogger<PaymentMethodService> log)
    {
        _db = db; _client = client; _paypal = paypal; _turns = turns; _log = log;
    }

    public async Task<PaymentMethodView> SaveAsync(string buyerId, CardDto cardDto, string? idempotencyKey, CancellationToken ct)
    {
        var c = CardValidation.Validate(cardDto);
        // The key is what this save is for: the shopper and the caller's own key (else a fresh one: each POST is its own intent).
        var intent = string.IsNullOrWhiteSpace(idempotencyKey) ? Guid.NewGuid().ToString("N") : idempotencyKey.Trim();
        var requestId = $"eshop-vault-{PaymentService.Hash(buyerId, 16)}-{PaymentService.Hash(intent, 24)}";
        var customerId = "eshop-" + PaymentService.Hash(buyerId, 20);

        using var turn = await _turns.Wait($"vault:{requestId}", ct);

        var setup = await _paypal.Write("CreateSetupToken", t => _client.Vault.CreateSetupToken(new VaultReq.CreateSetupTokenRequest
        {
            PayPalRequestId = requestId,
            Body = new Sdk.SetupTokenRequest
            {
                Customer = new Sdk.Customer { MerchantCustomerId = customerId },
                PaymentSource = new Sdk.SetupTokenRequestPaymentSource
                {
                    Card = new Sdk.SetupTokenRequestCard
                    {
                        Number = CardValidation.Digits(c.Number), Expiry = c.Expiry, SecurityCode = c.SecurityCode, Name = c.Name,
                        BillingAddress = CardValidation.ToSdk(c.BillingAddress)
                    }
                }
            }
        }, cancellationToken: t));

        if (setup.Status == SdkEnums.PaymentTokenStatus.PayerActionRequired || string.IsNullOrEmpty(setup.Id))
            throw new PaymentException(501, "PayPal requires the shopper to approve saving this card in a browser; that is not supported by this API.");

        var token = await _paypal.Write("CreatePaymentToken", t => _client.Vault.CreatePaymentToken(new VaultReq.CreatePaymentTokenRequest
        {
            PayPalRequestId = requestId,
            Body = new Sdk.PaymentTokenRequest
            {
                PaymentSource = new Sdk.PaymentTokenRequestPaymentSource
                {
                    Token = new Sdk.VaultTokenRequest { Id = setup.Id!, Type = SdkEnums.VaultTokenRequestType.SetupToken }
                }
            }
        }, cancellationToken: t));

        if (string.IsNullOrEmpty(token.Id))
            throw new PaymentException(502, "PayPal did not return a payment token.");

        // A repeat under the same key returns the same vault token: it is the same saved card.
        var existing = await _db.PaymentMethods.FirstOrDefaultAsync(m => m.BuyerId == buyerId && m.VaultTokenId == token.Id && !m.Deleted, ct);
        if (existing != null) return ToView(existing);

        var card = token.PaymentSource?.Card;
        var row = new PaymentMethod
        {
            BuyerId = buyerId,
            VaultTokenId = token.Id,
            Brand = card?.Brand?.Value ?? setup.PaymentSource?.Card?.Brand?.Value,
            Last4 = card?.LastDigits ?? setup.PaymentSource?.Card?.LastDigits ?? CardValidation.Digits(c.Number)[^4..],
            Expiry = card?.Expiry ?? setup.PaymentSource?.Card?.Expiry ?? c.Expiry
        };
        _db.PaymentMethods.Add(row);
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Payment method {PaymentMethodId} saved", row.Id);
        return ToView(row);
    }

    public async Task<List<PaymentMethodView>> ListAsync(string buyerId, CancellationToken ct) =>
        (await _db.PaymentMethods.AsNoTracking().Where(m => m.BuyerId == buyerId && !m.Deleted).OrderBy(m => m.CreatedAt).ToListAsync(ct))
        .Select(ToView).ToList();

    public async Task DeleteAsync(string buyerId, string paymentMethodId, CancellationToken ct)
    {
        // Only this caller's own, not-yet-deleted card; anything else is "not found".
        var row = await _db.PaymentMethods.FirstOrDefaultAsync(m => m.Id == paymentMethodId && m.BuyerId == buyerId && !m.Deleted, ct)
                  ?? throw new PaymentException(404, "Saved payment method not found.");
        try
        {
            await _paypal.Write("DeletePaymentToken", async t => { await _client.Vault.DeletePaymentToken(new VaultReq.DeletePaymentTokenRequest { Id = row.VaultTokenId }, cancellationToken: t); return true; });
        }
        catch (PayPalFailure f) when (f.PayPalStatus == 404)
        {
            // already gone at PayPal: that is the outcome we want
        }
        row.Deleted = true;
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Payment method {PaymentMethodId} deleted", row.Id);
    }

    private static PaymentMethodView ToView(PaymentMethod m) => new(m.Id, m.Brand, m.Last4, m.Expiry, m.CreatedAt);
}
