using System;
using System.Collections.Generic;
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
using PayPalServerSdk;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Vault;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record SavedCardView(string PaymentMethodId, string? Brand, string? LastDigits, string? Expiry, DateTimeOffset CreatedAt);

/// <summary>Vaults cards at PayPal (setup token, then payment token). Only brand, last digits and expiry are kept locally.</summary>
public class SavedCardService
{
    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _paypal;
    private readonly PayPalCaller _call;
    private readonly KeyedLock _locks;
    private readonly ILogger<SavedCardService> _logger;

    public SavedCardService(CatalogContext db, PayPalServerSdkClient paypal, PayPalCaller call, KeyedLock locks, ILogger<SavedCardService> logger)
    {
        _db = db; _paypal = paypal; _call = call; _locks = locks; _logger = logger;
    }

    private static SavedCardView ToView(SavedPaymentMethod s) => new(s.PayPalTokenId, s.Brand, s.LastDigits, s.Expiry, s.CreatedAt);

    private static string Hash(string value, int length) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant()[..length];

    public async Task<IReadOnlyList<SavedCardView>> ListAsync(string userId, CancellationToken ct) =>
        (await _db.SavedPaymentMethods.Where(s => s.UserId == userId && s.DeletedAt == null).OrderBy(s => s.Id).ToListAsync(ct))
            .Select(ToView).ToList();

    public Task<SavedCardView> SaveAsync(string userId, CardInput? card, string? idempotencyKey, CancellationToken ct) =>
        _locks.RunAsync($"cards:{userId}", async () =>
        {
            if (card == null) throw new PaymentException(400, "card is required.");
            var expiry = card.Validate();

            var key = string.IsNullOrWhiteSpace(idempotencyKey) ? null : idempotencyKey.Trim();
            if (key is { Length: > 128 }) throw new PaymentException(400, "idempotencyKey must be at most 128 characters.");

            if (key != null)
            {
                // the same save repeated: the card that is already saved is the success
                var done = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.UserId == userId && s.IdempotencyKey == key && s.DeletedAt == null, ct);
                if (done != null) return ToView(done);
            }

            var seed = key == null ? Guid.NewGuid().ToString("N") : Hash($"{userId}|{key}", 32);
            var merchantCustomerId = "eshop-" + Hash(userId, 16);

            var setup = await _call.WriteAsync("CreateSetupToken", c => _paypal.Vault.CreateSetupToken(new CreateSetupTokenRequest
            {
                PayPalRequestId = $"st-{seed}",
                Body = new SetupTokenRequest
                {
                    Customer = new Customer { MerchantCustomerId = merchantCustomerId },
                    PaymentSource = new SetupTokenRequestPaymentSource
                    {
                        Card = new SetupTokenRequestCard
                        {
                            Name = card.Name!.Trim(),
                            Number = card.NormalizedNumber,
                            Expiry = expiry,
                            SecurityCode = card.SecurityCode
                        }
                    }
                }
            }, cancellationToken: c));

            if (setup.Status == PaymentTokenStatus.PayerActionRequired
                || (setup.Links?.Any(l => string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase)) ?? false))
            {
                _logger.LogWarning("Saving a card requires payer action in a browser; not supported");
                throw new PaymentException(422, "PayPal requires the shopper to approve saving this card in a browser (payer action required). This API does not support that round-trip; the card was not saved.", "PAYER_ACTION_REQUIRED");
            }
            var setupId = setup.Id ?? throw new PaymentException(502, "PayPal did not return a setup token.");

            var token = await _call.WriteAsync("CreatePaymentToken", c => _paypal.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
            {
                PayPalRequestId = $"pt-{seed}",
                Body = new PaymentTokenRequest
                {
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Token = new VaultTokenRequest { Id = setupId, Type = VaultTokenRequestType.SetupToken }
                    }
                }
            }, cancellationToken: c));

            var tokenId = token.Id ?? throw new PaymentException(502, "PayPal did not return a payment token.");
            var vaulted = token.PaymentSource?.Card;
            var row = new SavedPaymentMethod
            {
                UserId = userId,
                PayPalTokenId = tokenId,
                PayPalCustomerId = token.Customer?.Id,
                Brand = vaulted?.Brand?.Value ?? setup.PaymentSource?.Card?.Brand?.Value,
                LastDigits = vaulted?.LastDigits ?? setup.PaymentSource?.Card?.LastDigits,
                Expiry = vaulted?.Expiry ?? setup.PaymentSource?.Card?.Expiry,
                IdempotencyKey = key
            };
            _db.SavedPaymentMethods.Add(row);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Saved card {TokenId} for a shopper (brand {Brand}, last digits {Last})", tokenId, row.Brand, row.LastDigits);
            return ToView(row);
        });

    public Task DeleteAsync(string userId, string paymentMethodId, CancellationToken ct) =>
        _locks.RunAsync($"cards:{userId}", async () =>
        {
            var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(
                s => s.UserId == userId && s.PayPalTokenId == paymentMethodId && s.DeletedAt == null, ct);
            // another shopper's card is indistinguishable from a missing one
            if (row == null) throw new PaymentException(404, "Saved payment method was not found.");

            var tokenId = row.PayPalTokenId;
            try
            {
                await _call.WriteAsync("DeletePaymentToken", async c => { await _paypal.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = tokenId }, cancellationToken: c); return 0; });
            }
            catch (PayPalApiException ex)
            {
                // settle against PayPal's record: a token that is gone is a successful delete
                try
                {
                    await _call.ReadAsync("GetPaymentToken", c => _paypal.Vault.GetPaymentToken(new GetPaymentTokenRequest { Id = tokenId }, cancellationToken: c), ct);
                    throw; // still there: the delete really failed
                }
                catch (PayPalApiException gone) when (gone.ProviderStatus == 404)
                {
                    _logger.LogInformation("Saved card {TokenId} was already gone at PayPal", tokenId);
                }
            }

            row.DeletedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
            return 0;
        });
}
