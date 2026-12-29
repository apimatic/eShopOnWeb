using System;
using System.Collections.Generic;
using System.Linq;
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

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class SavedCardService
{
    private const int MaxCards = 50;
    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _client;
    private readonly PayPalCaller _paypal;
    private readonly KeyedLock _locks;
    private readonly ILogger<SavedCardService> _logger;

    public SavedCardService(CatalogContext db, PayPalServerSdkClient client, PayPalCaller paypal, KeyedLock locks, ILogger<SavedCardService> logger)
    {
        _db = db; _client = client; _paypal = paypal; _locks = locks; _logger = logger;
    }

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    private static FaultInfo? Fault(ErrorPaymentMethodTokens? e) => FaultInfo.From(e);

    /// <summary>Safe description only - brand, last digits, expiry. Never card details.</summary>
    public static object ToView(SavedCard c) => new
    {
        paymentMethodId = c.VaultId,
        brand = c.Brand,
        lastDigits = c.LastDigits,
        expiry = c.Expiry,
        description = $"{c.Brand} ending in {c.LastDigits ?? "????"}" + (c.Expiry != null ? $" (exp {c.Expiry})" : ""),
        createdAt = c.CreatedAt
    };

    public async Task<object> SaveAsync(string buyerId, CardDetails card, string? idempotencyKey, CancellationToken ct)
    {
        card.Validate();
        if (idempotencyKey != null && (idempotencyKey.Length == 0 || idempotencyKey.Length > 64))
            throw new PaymentException(400, "idempotencyKey must be 1-64 characters.");

        using var _ = await _locks.AcquireAsync($"buyer:{buyerId}", ct);

        if (idempotencyKey != null)
        {
            var again = await _db.SavedCards.FirstOrDefaultAsync(c => c.BuyerId == buyerId && c.IdempotencyKey == idempotencyKey && c.DeletedAt == null, ct);
            if (again != null) return ToView(again);
        }
        if (await _db.SavedCards.CountAsync(c => c.BuyerId == buyerId && c.DeletedAt == null, ct) >= MaxCards)
            throw new PaymentException(409, $"At most {MaxCards} cards can be saved.");

        var buyerHash = Hash(buyerId);
        var merchantCustomerId = "u" + buyerHash[..24];          // opaque, no PII
        var keyPart = idempotencyKey != null ? Hash(idempotencyKey)[..24] : Guid.NewGuid().ToString("N");

        try
        {
            var setup = await _paypal.Run<SetupTokenResponse, CreateSetupTokenError>("CreateSetupToken",
                e => e.TryGetErrorPaymentMethodTokens(out var x) ? Fault(x) : null, c =>
                _client.Vault.CreateSetupToken(new CreateSetupTokenRequest
                {
                    PayPalRequestId = $"st-{buyerHash[..16]}-{keyPart}",
                    Body = new SetupTokenRequest
                    {
                        Customer = new Customer { MerchantCustomerId = merchantCustomerId },
                        PaymentSource = new SetupTokenRequestPaymentSource
                        {
                            Card = new SetupTokenRequestCard
                            {
                                Name = card.Name,
                                Number = card.CleanNumber,
                                Expiry = card.NormalizedExpiry(),
                                SecurityCode = card.SecurityCode,
                                BillingAddress = (card.BillingAddress ?? new BillingAddressInput()).ToSdk()
                            }
                        }
                    }
                }, cancellationToken: c));

            if (setup.Status == PaymentTokenStatus.PayerActionRequired)
                throw new PaymentException(409, "PayPal requires the shopper to approve saving this card in a browser (payer action required); this API does not support that flow.");
            if (string.IsNullOrEmpty(setup.Id)) throw new PaymentException(502, "PayPal returned no setup token.");

            var token = await _paypal.Run<PaymentTokenResponse, CreatePaymentTokenError>("CreatePaymentToken",
                e => e.TryGetErrorPaymentMethodTokens(out var x) ? Fault(x) : null, c =>
                _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
                {
                    PayPalRequestId = $"pt-{buyerHash[..16]}-{keyPart}",
                    Body = new PaymentTokenRequest
                    {
                        PaymentSource = new PaymentTokenRequestPaymentSource
                        {
                            Token = new VaultTokenRequest { Id = setup.Id!, Type = VaultTokenRequestType.SetupToken }
                        }
                    }
                }, cancellationToken: c));

            if (string.IsNullOrEmpty(token.Id)) throw new PaymentException(502, "PayPal returned no payment token.");
            var entity = token.PaymentSource?.Card;
            var saved = new SavedCard
            {
                BuyerId = buyerId,
                VaultId = token.Id!,
                PayPalCustomerId = token.Customer?.Id,
                Brand = entity?.Brand?.Value ?? "CARD",
                LastDigits = entity?.LastDigits,
                Expiry = entity?.Expiry,
                IdempotencyKey = idempotencyKey
            };
            _db.SavedCards.Add(saved);
            await _db.SaveChangesAsync(ct);
            return ToView(saved);
        }
        catch (PayPalCallException ex)
        {
            if (ex.Answered && ex.StatusInt is >= 400 and < 500 && ex.StatusInt is not (401 or 403 or 429))
                throw new PaymentException(422, $"PayPal refused to save the card ({ex.Fault?.Issues.FirstOrDefault() ?? ex.Fault?.Name}; debug_id {ex.Fault?.DebugId}).", ex);
            throw new PaymentException(502, "PayPal could not save the card right now. Retry with the same idempotencyKey to avoid a duplicate.", ex);
        }
    }

    public async Task<object> ListAsync(string buyerId, CancellationToken ct)
    {
        var cards = await _db.SavedCards.Where(c => c.BuyerId == buyerId && c.DeletedAt == null).OrderBy(c => c.Id).ToListAsync(ct);
        return new { paymentMethods = cards.Select(ToView), total = cards.Count, truncated = false };
    }

    /// <returns>true when a card was removed or was already removed (a repeat succeeds too); false when it is not the caller's.</returns>
    public async Task<bool> DeleteAsync(string buyerId, string paymentMethodId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync($"buyer:{buyerId}", ct);
        var card = await _db.SavedCards.Where(c => c.BuyerId == buyerId && c.VaultId == paymentMethodId)
            .OrderBy(c => c.DeletedAt != null).FirstOrDefaultAsync(ct);
        if (card == null) return false;
        if (card.DeletedAt != null) return true;
        try
        {
            await _paypal.Run<object?, DeletePaymentTokenError>("DeletePaymentToken",
                e => e.TryGetErrorPaymentMethodTokens(out var x) ? Fault(x) : null, async c =>
                { await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = card.VaultId }, cancellationToken: c); return null; });
        }
        catch (PayPalCallException ex) when (ex.Answered && ex.StatusInt == 404)
        {
            _logger.LogInformation("Vault token already gone at PayPal; marking removed locally");
        }
        catch (PayPalCallException ex)
        {
            throw new PaymentException(502, "PayPal could not remove the card right now; it is still saved. Please retry.", ex);
        }
        card.DeletedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        return true;
    }
}
