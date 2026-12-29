using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Requests.Vault;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Saved cards: vaulted at PayPal, owned by one shopper locally (vault id + safe description only).</summary>
public class PaymentMethodService
{
    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly KeyedLock _locks;
    private readonly ILogger<PaymentMethodService> _log;

    public PaymentMethodService(CatalogContext db, PayPalServerSdkClient client, PayPalSettings settings, KeyedLock locks, ILogger<PaymentMethodService> log)
    {
        _db = db; _client = client; _settings = settings; _locks = locks; _log = log;
    }

    private static string CustomerKey(string buyer) => "eshop_" + Fmt.Sha(buyer.ToLowerInvariant())[..24];

    public static string Describe(SavedPaymentMethod m) =>
        $"{m.Brand ?? "Card"} ending {m.LastDigits}{(m.Expiry is null ? "" : $", expires {m.Expiry}")}";

    public static PaymentMethodView ToView(SavedPaymentMethod m) =>
        new(m.VaultId, m.Brand, m.LastDigits, m.Expiry, m.CardholderName, Describe(m), m.CreatedAt);

    public static Address? ToAddress(BillingAddressDto? b)
    {
        if (b is null) return null;
        if (string.IsNullOrWhiteSpace(b.CountryCode))
            throw PaymentException.BadRequest("billingAddress.countryCode is required when a billing address is supplied.");
        return new Address
        {
            AddressLine1 = b.AddressLine1,
            AddressLine2 = b.AddressLine2,
            AdminArea2 = b.City,
            AdminArea1 = b.State,
            PostalCode = b.PostalCode,
            CountryCode = b.CountryCode
        };
    }

    public static void ValidateCard(CardDto? card)
    {
        if (card is null) throw PaymentException.BadRequest("Card details are required.");
        var digits = (card.Number ?? "").Replace(" ", "").Replace("-", "");
        if (digits.Length is < 13 or > 19 || !digits.All(char.IsDigit))
            throw PaymentException.BadRequest("card.number must be 13-19 digits.");
        if (card.Expiry is null || !System.Text.RegularExpressions.Regex.IsMatch(card.Expiry, @"^\d{4}-(0[1-9]|1[0-2])$"))
            throw PaymentException.BadRequest("card.expiry must be YYYY-MM.");
        if (card.SecurityCode is null || !System.Text.RegularExpressions.Regex.IsMatch(card.SecurityCode, @"^\d{3,4}$"))
            throw PaymentException.BadRequest("card.securityCode must be 3-4 digits.");
    }

    public async Task<PaymentMethodView> SaveAsync(string buyer, CardDto? card, CancellationToken ct)
    {
        ValidateCard(card);
        var number = card!.Number!.Replace(" ", "").Replace("-", "");
        // Same shopper + same card => same request id, so a double submit vaults one card (PayPal remembers the id).
        var requestId = Fmt.Hmac(_settings.ClientSecret, $"vault:{buyer}:{number}:{card.Expiry}");

        var response = await PayPalCall.Run<PaymentTokenResponse, CreatePaymentTokenError>(_log, "CreatePaymentToken",
            () => _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new PaymentTokenRequest
                {
                    Customer = new Customer { MerchantCustomerId = CustomerKey(buyer) },
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Card = new PaymentTokenRequestCard
                        {
                            Name = card.Name,
                            Number = number,
                            Expiry = card.Expiry,
                            SecurityCode = card.SecurityCode,
                            BillingAddress = ToAddress(card.BillingAddress)
                        }
                    }
                }
            }, cancellationToken: ct),
            e => e.TryGetErrorPaymentMethodTokens(out var b) ? PayPalErrorInfo.From(b) : null);

        if (string.IsNullOrEmpty(response.Id))
            throw new PaymentException(422, "PayPal did not vault the card (no payment token returned).", "vault_failed");

        using var _ = await _locks.AcquireAsync($"vault:{buyer}", ct);
        var existing = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.BuyerId == buyer && m.VaultId == response.Id, ct);
        if (existing is not null) return ToView(existing);

        var c = response.PaymentSource?.Card;
        var row = new SavedPaymentMethod
        {
            BuyerId = buyer,
            VaultId = response.Id,
            CustomerId = response.Customer?.Id ?? CustomerKey(buyer),
            Brand = c?.Brand?.Value,
            LastDigits = c?.LastDigits ?? number[^4..],
            Expiry = c?.Expiry ?? card.Expiry,
            CardholderName = c?.Name ?? card.Name
        };
        _db.SavedPaymentMethods.Add(row);
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Saved card {VaultId} for a shopper", row.VaultId);
        return ToView(row);
    }

    /// <summary>The caller's cards that PayPal still holds. A card gone from the vault is dropped locally.</summary>
    public async Task<List<PaymentMethodView>> ListAsync(string buyer, CancellationToken ct)
    {
        var rows = await _db.SavedPaymentMethods.Where(m => m.BuyerId == buyer).OrderBy(m => m.Id).ToListAsync(ct);
        var gone = new List<SavedPaymentMethod>();
        foreach (var customerRows in rows.GroupBy(r => r.CustomerId))
        {
            var live = await LiveTokenIdsAsync(customerRows.Key, ct);
            // The listing is eventually consistent, so a card missing from it is only dropped once PayPal confirms by id it is gone.
            foreach (var row in customerRows.Where(r => live is not null && !live.Contains(r.VaultId)))
                if (!await ExistsAtPayPalAsync(row, ct)) gone.Add(row);
        }
        if (gone.Count > 0)
        {
            _db.SavedPaymentMethods.RemoveRange(gone);
            await _db.SaveChangesAsync(ct);
            rows = rows.Except(gone).ToList();
        }
        return rows.Select(ToView).ToList();
    }

    /// <summary>All token ids PayPal lists for the customer, or null when the listing was cut short by PayPal's 5x10 page limit.</summary>
    private async Task<HashSet<string>?> LiveTokenIdsAsync(string customerId, CancellationToken ct)
    {
        var ids = new HashSet<string>();
        for (var page = 1; page <= 10; page++)
        {
            var resp = await PayPalCall.Run<CustomerVaultPaymentTokensResponse, ListCustomerPaymentTokensError>(_log, "ListCustomerPaymentTokens",
                () => _client.Vault.ListCustomerPaymentTokens(new ListCustomerPaymentTokensRequest { CustomerId = customerId, Page = page, PageSize = 5, TotalRequired = true }, cancellationToken: ct),
                e => e.TryGetErrorPaymentMethodTokens(out var b) ? PayPalErrorInfo.From(b) : null);
            var tokens = resp.PaymentTokens ?? [];
            foreach (var t in tokens) if (t.Id is not null) ids.Add(t.Id);
            if (tokens.Count < 5 || page >= (resp.TotalPages ?? page)) return ids;
        }
        return null;
    }

    private async Task<bool> ExistsAtPayPalAsync(SavedPaymentMethod row, CancellationToken ct)
    {
        try
        {
            var token = await PayPalCall.Run<PaymentTokenResponse, GetPaymentTokenError>(_log, "GetPaymentToken",
                () => _client.Vault.GetPaymentToken(new GetPaymentTokenRequest { Id = row.VaultId }, cancellationToken: ct),
                e => e.TryGetErrorPaymentMethodTokens(out var b) ? PayPalErrorInfo.From(b) : null);
            return token.Id == row.VaultId;
        }
        catch (PaymentException ex) when (ex.PayPalStatus == 404)
        {
            return false;
        }
    }

    /// <summary>Invariant: a card used to pay is one this shopper vaulted (ownership row) AND that PayPal still holds.</summary>
    public async Task<SavedPaymentMethod> RequireUsableAsync(string buyer, string paymentMethodId, CancellationToken ct)
    {
        var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.BuyerId == buyer && m.VaultId == paymentMethodId, ct)
                  ?? throw PaymentException.NotFound("Saved card");
        if (await ExistsAtPayPalAsync(row, ct)) return row;
        _db.SavedPaymentMethods.Remove(row);
        await _db.SaveChangesAsync(ct);
        throw PaymentException.NotFound("Saved card");
    }

    public async Task DeleteAsync(string buyer, string paymentMethodId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync($"vault:{buyer}", ct);
        var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.BuyerId == buyer && m.VaultId == paymentMethodId, ct)
                  ?? throw PaymentException.NotFound("Saved card");
        try
        {
            await PayPalCall.Run<object?, DeletePaymentTokenError>(_log, "DeletePaymentToken", async () =>
            {
                await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = row.VaultId }, cancellationToken: ct);
                return null;
            }, e => e.TryGetErrorPaymentMethodTokens(out var b) ? PayPalErrorInfo.From(b) : null);
        }
        catch (PaymentException ex) when (ex.PayPalStatus == 404)
        {
            // already gone at PayPal: the delete is done
        }
        _db.SavedPaymentMethods.Remove(row);
        await _db.SaveChangesAsync(ct);
    }
}
