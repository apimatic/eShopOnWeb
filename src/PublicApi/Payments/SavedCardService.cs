using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed class SavedCardService
{
    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly PayPalSettings _settings;
    private readonly KeyedLock _locks;
    private readonly ILogger<SavedCardService> _logger;

    public SavedCardService(CatalogContext db, PayPalGateway paypal, PayPalSettings settings, KeyedLock locks, ILogger<SavedCardService> logger)
    {
        _db = db; _paypal = paypal; _settings = settings; _locks = locks; _logger = logger;
    }

    public static PaymentMethodDto ToDto(SavedPaymentMethod m) =>
        new(m.Id, m.Brand, m.LastDigits, m.Expiry, $"{m.Brand} ending {m.LastDigits}, expires {m.Expiry}", m.CreatedAt);

    public async Task<PaymentMethodDto> SaveAsync(string ownerId, CardInput? card)
    {
        var (number, expiry) = CardMapper.Validate(card);
        var last4 = number[^4..];

        // Same owner + same card = same saved card (a double click or a retry never vaults twice).
        var fp = CardMapper.Fingerprint(_settings.ClientSecret, ownerId, number, expiry);
        var merchantCustomerId = "u" + CardMapper.Hash(ownerId);   // stable, PayPal-safe, carries no personal data
        using var turn = await _locks.AcquireAsync($"card:{ownerId}");

        var setup = await _paypal.CreateSetupToken($"card-{fp}-s", merchantCustomerId, new SetupTokenRequestCard
        {
            Name = card!.Name,
            Number = number,
            Expiry = expiry,
            SecurityCode = card.SecurityCode,
            BillingAddress = CardMapper.Billing(card.BillingAddress)
        });
        if (setup.Status == PaymentTokenStatus.PayerActionRequired)
            throw new PaymentException(HttpStatusCode.UnprocessableEntity, "payer_action_required",
                "PayPal requires the shopper to approve this card in a browser; that is not supported.");

        var tokenId = setup.Id;
        string? customerId = setup.Customer?.Id;
        string? brand = setup.PaymentSource?.Card?.Brand?.Value;
        string? digits = setup.PaymentSource?.Card?.LastDigits;
        string? exp = setup.PaymentSource?.Card?.Expiry;

        PaymentTokenResponse token;
        try
        {
            token = await _paypal.CreatePaymentToken($"card-{CardMapper.Hash(setup.Id!)}-p", merchantCustomerId, setup.Id!);
        }
        catch (PaymentException ex) when (ex.Code is "provider_error" or "unknown_outcome" && !string.IsNullOrEmpty(setup.Customer?.Id))
        {
            // The write may have landed (or the card is already vaulted for this customer): settle against PayPal's own record.
            var (tokens, _) = await _paypal.ListCustomerPaymentTokens(setup.Customer!.Id!);
            var found = tokens.FirstOrDefault(t => t.PaymentSource?.Card is { } c && c.LastDigits == last4 && c.Expiry == expiry);
            if (found is null) throw;
            token = found;
        }
        if (token.Id is null) throw new PaymentException(HttpStatusCode.BadGateway, "provider_error", "PayPal did not return a vault id.");
        customerId = token.Customer?.Id ?? customerId;
        var cardEntity = token.PaymentSource?.Card;
        brand = cardEntity?.Brand?.Value ?? brand;
        digits = cardEntity?.LastDigits ?? digits;
        exp = cardEntity?.Expiry ?? exp;

        // Same card -> same PayPal request ids -> PayPal replays the same vault token; the same token is the same saved card.
        var dup = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.OwnerId == ownerId && m.PayPalTokenId == token.Id && m.DeletedAt == null);
        if (dup is not null) return ToDto(dup);

        var row = new SavedPaymentMethod
        {
            OwnerId = ownerId,
            PayPalTokenId = token.Id,
            PayPalCustomerId = customerId,
            Brand = string.IsNullOrWhiteSpace(brand) ? "CARD" : brand!,
            LastDigits = string.IsNullOrWhiteSpace(digits) ? last4 : digits!,
            Expiry = string.IsNullOrWhiteSpace(exp) ? expiry : exp!
        };
        _db.SavedPaymentMethods.Add(row);
        await _db.SaveChangesAsync();
        _logger.LogInformation("Saved payment method {PaymentMethodId} for owner (vault token {Token})", row.Id, row.PayPalTokenId);
        return ToDto(row);
    }

    public async Task<IReadOnlyList<PaymentMethodDto>> ListAsync(string ownerId) =>
        (await _db.SavedPaymentMethods.AsNoTracking()
            .Where(m => m.OwnerId == ownerId && m.DeletedAt == null)
            .OrderBy(m => m.Id).ToListAsync()).Select(ToDto).ToList();

    public async Task DeleteAsync(string ownerId, int id)
    {
        using var turn = await _locks.AcquireAsync($"card:{ownerId}");
        var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.Id == id && m.OwnerId == ownerId && m.DeletedAt == null);
        if (row is null) throw PaymentException.NotFound("Payment method");
        await _paypal.DeletePaymentToken(row.PayPalTokenId);
        row.DeletedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync();
        _logger.LogInformation("Deleted payment method {PaymentMethodId}", id);
    }
}
