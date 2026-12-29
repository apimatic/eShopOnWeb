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

public record SavedCardDto(string PaymentMethodId, string Brand, string Last4, string? Expiry, string Description, DateTimeOffset CreatedAt);

/// <summary>Saved cards: vaulting at PayPal (setup token -> payment token), listing and removal. Owner-scoped.</summary>
public class CardService
{
    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _client;
    private readonly PayPalCaller _pp;
    private readonly PayPalSettings _settings;
    private readonly ILogger<CardService> _log;

    public CardService(CatalogContext db, PayPalServerSdkClient client, PayPalCaller pp, PayPalSettings settings, ILogger<CardService> log)
    {
        _db = db; _client = client; _pp = pp; _settings = settings; _log = log;
    }

    public static SavedCardDto ToDto(SavedCard c) => new(c.PaymentMethodId, c.Brand, c.Last4, c.Expiry,
        $"{c.Brand} ending {c.Last4}" + (c.Expiry is null ? "" : $", expires {c.Expiry}"), c.CreatedAt);

    /// <summary>A stable, non-reversible per-shopper handle for PayPal's merchant_customer_id (not the raw username).</summary>
    private static string CustomerKey(string owner) =>
        "u" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("eshop-customer:" + owner.ToLowerInvariant())))[..30].ToLowerInvariant();

    public async Task<SavedCardDto> SaveAsync(string owner, CardInput card)
    {
        var (number, expiry, cvc) = card.Validated();
        using var cts = new CancellationTokenSource(_settings.CallBudget); // a hang-up must not cut the write
        var ct = cts.Token;

        // Both token requests carry a key that is the same for SDK resends of THIS attempt.
        var attemptKey = Guid.NewGuid().ToString("N");
        SetupTokenResponse setup;
        PaymentTokenResponse token;
        try
        {
            setup = await _pp.Run<SetupTokenResponse, CreateSetupTokenError>("CreateSetupToken",
                () => _client.Vault.CreateSetupToken(new CreateSetupTokenRequest
                {
                    PayPalRequestId = "setup-" + attemptKey,
                    Body = new SetupTokenRequest
                    {
                        Customer = new Customer { MerchantCustomerId = CustomerKey(owner) },
                        PaymentSource = new SetupTokenRequestPaymentSource
                        {
                            Card = new SetupTokenRequestCard
                            {
                                Name = card.Name,
                                Number = number,
                                Expiry = expiry,
                                SecurityCode = cvc,
                                BillingAddress = ToAddress(card.BillingAddress)
                            }
                        }
                    }
                }, cancellationToken: ct),
                e => PayPalCaller.Info(e.TryGetErrorPaymentMethodTokens(out var x) ? x : null), ct);

            if (setup.Status == PaymentTokenStatus.PayerActionRequired || string.IsNullOrEmpty(setup.Id))
                throw new PaymentException(409, "payer_action_required",
                    "PayPal requires the shopper to approve this card in a browser, which this API does not support.");

            token = await _pp.Run<PaymentTokenResponse, CreatePaymentTokenError>("CreatePaymentToken",
                () => _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
                {
                    PayPalRequestId = "token-" + attemptKey,
                    Body = new PaymentTokenRequest
                    {
                        PaymentSource = new PaymentTokenRequestPaymentSource
                        {
                            Token = new VaultTokenRequest { Id = setup.Id!, Type = VaultTokenRequestType.SetupToken }
                        }
                    }
                }, cancellationToken: ct),
                e => PayPalCaller.Info(e.TryGetErrorPaymentMethodTokens(out var x) ? x : null), ct);
        }
        catch (PayPalFailure f)
        {
            throw PayPalCaller.ToPaymentException(f, "Saving the card failed");
        }

        if (string.IsNullOrEmpty(token.Id))
            throw new PaymentException(502, "paypal_bad_response", "PayPal did not return a saved-card token.");

        var src = token.PaymentSource?.Card;
        var row = new SavedCard
        {
            OwnerId = owner,
            VaultTokenId = token.Id!,
            VaultCustomerId = token.Customer?.Id ?? setup.Customer?.Id,
            Brand = src?.Brand?.Value ?? "CARD",
            Last4 = src?.LastDigits ?? number[^4..],
            Expiry = src?.Expiry ?? expiry
        };
        _db.SavedCards.Add(row);
        await _db.SaveChangesAsync(CancellationToken.None);
        _log.LogInformation("Saved card {PaymentMethodId} for a shopper (vault token {VaultToken})", row.PaymentMethodId, row.VaultTokenId);
        return ToDto(row);
    }

    public async Task<List<SavedCardDto>> ListAsync(string owner)
    {
        var rows = await _db.SavedCards.AsNoTracking().Where(c => c.OwnerId == owner)
            .OrderBy(c => c.Id).ToListAsync();
        return rows.Select(ToDto).ToList();
    }

    /// <summary>Removes the vault token at PayPal, then the local row. 404 for unknown or someone else's card.</summary>
    public async Task DeleteAsync(string owner, string paymentMethodId)
    {
        var row = await _db.SavedCards.FirstOrDefaultAsync(c => c.OwnerId == owner && c.PaymentMethodId == paymentMethodId)
                  ?? throw new PaymentException(404, "not_found", "Saved card not found.");
        using var cts = new CancellationTokenSource(_settings.CallBudget);
        var ct = cts.Token;
        try
        {
            try
            {
                await _pp.Run<int, DeletePaymentTokenError>("DeletePaymentToken",
                    async () => { await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = row.VaultTokenId }, cancellationToken: ct); return 0; },
                    e => PayPalCaller.Info(e.TryGetErrorPaymentMethodTokens(out var x) ? x : null), ct);
            }
            catch (PayPalFailure f)
            {
                // No idempotency key exists for delete: settle by reading the token. Gone = success.
                using var settle = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                if (!await IsGoneAsync(row.VaultTokenId, settle.Token))
                    throw PayPalCaller.ToPaymentException(f, "Removing the card failed");
            }
        }
        catch (PayPalFailure f)
        {
            throw PayPalCaller.ToPaymentException(f, "Removing the card failed");
        }

        _db.SavedCards.Remove(row);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task<bool> IsGoneAsync(string vaultTokenId, CancellationToken ct)
    {
        try
        {
            await _pp.Run<PaymentTokenResponse, GetPaymentTokenError>("GetPaymentToken",
                () => _client.Vault.GetPaymentToken(new GetPaymentTokenRequest { Id = vaultTokenId }, cancellationToken: ct),
                e => PayPalCaller.Info(e.TryGetErrorPaymentMethodTokens(out var x) ? x : null), ct);
            return false;
        }
        catch (PayPalFailure f) when (f.Status == 404) { return true; }
        catch (PayPalFailure) { return false; }
    }

    /// <summary>
    /// The saved card the shopper may pay with: owned by them AND still present in the PayPal vault.
    /// Throws 404 otherwise (and forgets a row whose token is gone).
    /// </summary>
    public async Task<SavedCard> ResolveForPaymentAsync(string owner, string paymentMethodId, CancellationToken ct)
    {
        var row = await _db.SavedCards.FirstOrDefaultAsync(c => c.OwnerId == owner && c.PaymentMethodId == paymentMethodId, ct)
                  ?? throw new PaymentException(404, "not_found", "Saved card not found.");
        try
        {
            var live = await _pp.Run<PaymentTokenResponse, GetPaymentTokenError>("GetPaymentToken",
                () => _client.Vault.GetPaymentToken(new GetPaymentTokenRequest { Id = row.VaultTokenId }, cancellationToken: ct),
                e => PayPalCaller.Info(e.TryGetErrorPaymentMethodTokens(out var x) ? x : null), ct);
            if (row.VaultCustomerId is not null && live.Customer?.Id is { } cid && cid != row.VaultCustomerId)
                throw new PaymentException(404, "not_found", "Saved card not found.");
        }
        catch (PayPalFailure f) when (f.Status == 404)
        {
            _db.SavedCards.Remove(row);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw new PaymentException(404, "not_found", "That saved card no longer exists.");
        }
        catch (PayPalFailure f)
        {
            throw PayPalCaller.ToPaymentException(f, "Checking the saved card failed");
        }
        return row;
    }

    internal static Address? ToAddress(BillingAddressInput? a) => a is null ? null : new Address
    {
        AddressLine1 = a.AddressLine1,
        AddressLine2 = a.AddressLine2,
        AdminArea2 = a.City,
        AdminArea1 = a.State,
        PostalCode = a.PostalCode,
        CountryCode = a.CountryCode!.Trim().ToUpperInvariant()
    };
}
