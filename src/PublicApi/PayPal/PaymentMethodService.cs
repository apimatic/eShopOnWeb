using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Vault;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

/// <summary>Saved cards: vaulted at PayPal, only a token and a safe description are kept locally.</summary>
public class PaymentMethodService
{
    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _paypal;
    private readonly PayPalCaller _caller;
    private readonly Converge _converge;
    private readonly ILogger<PaymentMethodService> _logger;

    public PaymentMethodService(CatalogContext db, PayPalServerSdkClient paypal, PayPalCaller caller, Converge converge,
        ILogger<PaymentMethodService> logger)
    {
        _db = db; _paypal = paypal; _caller = caller; _converge = converge; _logger = logger;
    }

    public async Task<PaymentMethodDto> SaveAsync(string ownerId, CardInput card, string? requestId)
    {
        if (!card.IsComplete)
            throw new PaymentRuleException(HttpStatusCode.BadRequest, "Card number, expiry (YYYY-MM) and securityCode are required.");
        if (requestId is { Length: > 64 })
            throw new PaymentRuleException(HttpStatusCode.BadRequest, "requestId is at most 64 characters.");

        using var budget = PayPalServiceCollectionExtensions.Budget();
        var ct = budget.Token;

        // A caller-supplied request id doubles as the PayPal idempotency key, so a repeat replays the
        // same vaulted token instead of vaulting twice. Without one, each call is a new card.
        string? key = string.IsNullOrWhiteSpace(requestId) ? null : $"eshop-card-{Hash(ownerId, 16)}-{Hash(requestId, 24)}";
        if (key is null) return await SaveCoreAsync(ownerId, card, null, null, ct);

        return await _converge.Once("card-" + key,
            async c =>
            {
                var done = await _db.SavedPaymentMethods.AsNoTracking().FirstOrDefaultAsync(
                    m => m.OwnerId == ownerId && m.RequestKey == key && m.DeletedAt == null, c);
                return done is null ? null : ToDto(done);
            },
            async c =>
            {
                // a deleted card must not replay its consumed PayPal setup token: later saves get a new generation
                var generation = await _db.SavedPaymentMethods.CountAsync(m => m.OwnerId == ownerId && m.RequestKey == key, c);
                return await SaveCoreAsync(ownerId, card, generation == 0 ? key : $"{key}-g{generation}", key, c);
            }, ct);
    }

    private async Task<PaymentMethodDto> SaveCoreAsync(string ownerId, CardInput card, string? key, string? requestKey, CancellationToken ct)
    {
        var setup = await _caller.Run<SetupTokenResponse, CreateSetupTokenError>("CreateSetupToken", () => _paypal.Vault.CreateSetupToken(
            new CreateSetupTokenRequest
            {
                PayPalRequestId = key is null ? null : key + "-setup",
                Body = new SetupTokenRequest
                {
                    PaymentSource = new SetupTokenRequestPaymentSource
                    {
                        Card = new SetupTokenRequestCard
                        {
                            Name = card.Name,
                            Number = card.Number,
                            Expiry = card.Expiry,
                            SecurityCode = card.SecurityCode,
                            BillingAddress = string.IsNullOrWhiteSpace(card.BillingCountryCode) ? null : new PayPalServerSdk.Models.Address
                            {
                                CountryCode = card.BillingCountryCode!,
                                PostalCode = card.BillingPostalCode,
                                AddressLine1 = card.BillingAddressLine1,
                                AdminArea2 = card.BillingCity,
                                AdminArea1 = card.BillingState
                            }
                        }
                    }
                }
            }, cancellationToken: ct), PayPalCaller.Describe);

        if (setup.Status == PaymentTokenStatus.PayerActionRequired
            || setup.Links?.Any(l => l.Rel is "approve" or "payer-action") == true)
            throw new PaymentRuleException(HttpStatusCode.UnprocessableEntity,
                "PayPal requires the shopper to approve saving this card in a browser; that is not supported.");
        if (setup.Id is null)
            throw new PayPalGatewayException("PayPal returned no setup token.", HttpStatusCode.BadGateway);

        var token = await _caller.Run<PaymentTokenResponse, CreatePaymentTokenError>("CreatePaymentToken", () => _paypal.Vault.CreatePaymentToken(
            new CreatePaymentTokenRequest
            {
                PayPalRequestId = key is null ? null : key + "-token",
                Body = new PaymentTokenRequest
                {
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Token = new VaultTokenRequest { Id = setup.Id, Type = VaultTokenRequestType.SetupToken }
                    }
                }
            }, cancellationToken: ct), PayPalCaller.Describe);
        if (token.Id is null)
            throw new PayPalGatewayException("PayPal returned no payment token.", HttpStatusCode.BadGateway);

        var existing = await _db.SavedPaymentMethods.FirstOrDefaultAsync(
            m => m.PayPalTokenId == token.Id && m.OwnerId == ownerId && m.DeletedAt == null, ct);
        if (existing is not null) return ToDto(existing);

        var c2 = token.PaymentSource?.Card;
        var row = new SavedPaymentMethod
        {
            OwnerId = ownerId,
            PayPalTokenId = token.Id,
            Brand = c2?.Brand?.Value ?? setup.PaymentSource?.Card?.Brand?.Value,
            LastDigits = c2?.LastDigits ?? setup.PaymentSource?.Card?.LastDigits ?? Last4(card.Number),
            Expiry = c2?.Expiry ?? setup.PaymentSource?.Card?.Expiry ?? card.Expiry,
            CreatedAt = DateTimeOffset.UtcNow,
            RequestKey = requestKey
        };
        _db.SavedPaymentMethods.Add(row);
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Saved payment method {PaymentMethodId} for a shopper (token {TokenId})", row.Id, token.Id);
        return ToDto(row);
    }

    public async Task<List<PaymentMethodDto>> ListAsync(string ownerId, CancellationToken ct)
    {
        var rows = await _db.SavedPaymentMethods.AsNoTracking()
            .Where(m => m.OwnerId == ownerId && m.DeletedAt == null).OrderBy(m => m.Id).ToListAsync(ct);
        return rows.Select(ToDto).ToList();
    }

    public async Task DeleteAsync(string ownerId, int paymentMethodId)
    {
        using var budget = PayPalServiceCollectionExtensions.Budget();
        var ct = budget.Token;
        var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(
            m => m.Id == paymentMethodId && m.OwnerId == ownerId && m.DeletedAt == null, ct)
            ?? throw new PaymentRuleException(HttpStatusCode.NotFound, "Saved card not found.");

        try
        {
            await _caller.Run<object, DeletePaymentTokenError>("DeletePaymentToken", async () =>
            {
                await _paypal.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = row.PayPalTokenId }, cancellationToken: ct);
                return new object();
            }, null);
        }
        catch (PayPalGatewayException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            // already gone at PayPal: that is the outcome we wanted
        }

        row.DeletedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private static PaymentMethodDto ToDto(SavedPaymentMethod m) => new()
    {
        PaymentMethodId = m.Id,
        Brand = m.Brand,
        LastDigits = m.LastDigits,
        Expiry = m.Expiry,
        Description = $"{m.Brand ?? "Card"} ending {m.LastDigits}" + (m.Expiry is null ? "" : $" (exp {m.Expiry})"),
        CreatedAt = m.CreatedAt
    };

    private static string? Last4(string? number)
    {
        var digits = new string((number ?? "").Where(char.IsDigit).ToArray());
        return digits.Length >= 4 ? digits[^4..] : null;
    }

    private static string Hash(string s, int len) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..len].ToLowerInvariant();
}
