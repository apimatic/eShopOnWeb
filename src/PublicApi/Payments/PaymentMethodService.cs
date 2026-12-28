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
using PayPalServerSdk.Requests.Vault;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record BillingAddressInput(string? AddressLine1, string? AddressLine2, string? City, string? State, string? PostalCode, string? CountryCode);
/// <summary>Card input. Never logged, never persisted.</summary>
public class CardInput
{
    public string? Number { get; set; }
    public string? Expiry { get; set; }   // YYYY-MM
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }

    public override string ToString() => "CardInput(redacted)";

    public void Validate()
    {
        var digits = new string((Number ?? "").Where(char.IsDigit).ToArray());
        if (digits.Length < 12 || digits.Length > 19) throw PaymentProblem.Invalid("card.number is not a valid card number.");
        if (!System.Text.RegularExpressions.Regex.IsMatch(Expiry ?? "", @"^[0-9]{4}-(0[1-9]|1[0-2])$"))
            throw PaymentProblem.Invalid("card.expiry must be YYYY-MM.");
        Number = digits;
    }
}
public record SavedCardView(string PaymentMethodId, string? Brand, string? Last4, string? Expiry, string? NameOnCard, string Description, DateTimeOffset CreatedAt);

public class PaymentMethodService
{
    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _paypal;
    private readonly KeyedLocks _locks;
    private readonly ILogger<PaymentMethodService> _log;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);

    public PaymentMethodService(CatalogContext db, PayPalServerSdkClient paypal, KeyedLocks locks, ILogger<PaymentMethodService> log)
    {
        _db = db; _paypal = paypal; _locks = locks; _log = log;
    }

    /// <summary>Deterministic vault customer id for a shopper (max 22 chars of [0-9a-zA-Z_-], the Customer.Id limit).</summary>
    public static string CustomerIdFor(string buyerId) =>
        "es" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(buyerId.ToLowerInvariant()))).Substring(0, 20).ToLowerInvariant();

    public static SavedCardView ToView(SavedPaymentMethod m) => new(
        m.Id, m.Brand, m.Last4, m.Expiry, m.NameOnCard,
        $"{m.Brand ?? "Card"} ending {m.Last4} (exp {m.Expiry})", m.CreatedAt);

    public async Task<List<SavedCardView>> ListAsync(string buyerId, CancellationToken ct) =>
        (await _db.SavedPaymentMethods.Where(m => m.BuyerId == buyerId).OrderBy(m => m.CreatedAt).ToListAsync(ct)).Select(ToView).ToList();

    public async Task<SavedPaymentMethod> GetOwnedAsync(string buyerId, string id, CancellationToken ct) =>
        await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.Id == id && m.BuyerId == buyerId, ct)
        ?? throw PaymentProblem.NotFound("Saved card");

    public Task<SavedCardView> SaveAsync(string buyerId, CardInput card, string? idempotencyKey)
    {
        card.Validate();
        using var cts = new CancellationTokenSource(Budget); // a write runs on its own budget, not the caller's abort
        var ct = cts.Token;
        return _locks.RunAsync("pm:" + buyerId, async () =>
        {
            if (!string.IsNullOrWhiteSpace(idempotencyKey))
            {
                var same = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.BuyerId == buyerId && m.RequestKey == idempotencyKey, ct);
                if (same is not null) return ToView(same);
            }

            var customerId = CustomerIdFor(buyerId);
            string? requestId = string.IsNullOrWhiteSpace(idempotencyKey) ? null
                : "eshop-vault-" + Hex(customerId + "|" + idempotencyKey, 40);

            var body = new PaymentTokenRequest
            {
                Customer = new Customer { Id = customerId, MerchantCustomerId = customerId },
                PaymentSource = new PaymentTokenRequestPaymentSource
                {
                    Card = new PaymentTokenRequestCard
                    {
                        Name = card.Name,
                        Number = card.Number,
                        Expiry = card.Expiry,
                        SecurityCode = card.SecurityCode,
                        BillingAddress = card.BillingAddress is null ? null : new Address
                        {
                            AddressLine1 = card.BillingAddress.AddressLine1,
                            AddressLine2 = card.BillingAddress.AddressLine2,
                            AdminArea2 = card.BillingAddress.City,
                            AdminArea1 = card.BillingAddress.State,
                            PostalCode = card.BillingAddress.PostalCode,
                            CountryCode = card.BillingAddress.CountryCode ?? "US"
                        }
                    }
                }
            };

            PaymentTokenResponse token;
            try
            {
                token = await PayPalGateway.Tokens<PaymentTokenResponse, CreatePaymentTokenError>("CreatePaymentToken", _log,
                    () => _paypal.Vault.CreatePaymentToken(new CreatePaymentTokenRequest { Body = body, PayPalRequestId = requestId }, cancellationToken: ct),
                    e => e.TryGetErrorPaymentMethodTokens(out var x) ? x : null);
            }
            catch (PayPalCallException ex) when (ex.OutcomeUnknown)
            {
                // The card may have been vaulted: look for it by brand-agnostic last4 + expiry among the shopper's PayPal tokens.
                var found = await FindVaultedAsync(customerId, card, ct);
                if (found is null) throw new PaymentProblem(504, "outcome_unknown", "PayPal did not answer; the card was not saved. Please retry.", ex);
                token = found;
            }
            catch (PayPalCallException ex)
            {
                throw new PaymentProblem(ex.StatusCode is { } s && (int)s is 400 or 422 ? 422 : 502, "card_rejected",
                    "PayPal could not save this card" + (ex.Issues.Count > 0 ? $" ({string.Join(", ", ex.Issues)})" : "") + ".", ex);
            }

            if (string.IsNullOrEmpty(token.Id)) throw new PaymentProblem(502, "paypal_error", "PayPal did not return a token for the card.");
            var existing = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.BuyerId == buyerId && m.PayPalTokenId == token.Id, ct);
            if (existing is not null) return ToView(existing);

            var entity = new SavedPaymentMethod
            {
                BuyerId = buyerId,
                PayPalCustomerId = token.Customer?.Id ?? customerId,
                PayPalTokenId = token.Id,
                Brand = token.PaymentSource?.Card?.Brand?.Value,
                Last4 = token.PaymentSource?.Card?.LastDigits ?? card.Number![^4..],
                Expiry = token.PaymentSource?.Card?.Expiry ?? card.Expiry,
                NameOnCard = token.PaymentSource?.Card?.Name ?? card.Name,
                RequestKey = string.IsNullOrWhiteSpace(idempotencyKey) ? null : idempotencyKey
            };
            _db.SavedPaymentMethods.Add(entity);
            await _db.SaveChangesAsync(ct);
            return ToView(entity);
        });
    }

    private async Task<PaymentTokenResponse?> FindVaultedAsync(string customerId, CardInput card, CancellationToken ct)
    {
        var last4 = card.Number![^4..];
        for (var page = 1; page <= 10; page++)
        {
            var res = await PayPalGateway.Tokens<CustomerVaultPaymentTokensResponse, ListCustomerPaymentTokensError>("ListCustomerPaymentTokens", _log,
                () => _paypal.Vault.ListCustomerPaymentTokens(new ListCustomerPaymentTokensRequest { CustomerId = customerId, Page = page, PageSize = 5, TotalRequired = true }, cancellationToken: ct),
                e => e.TryGetErrorPaymentMethodTokens(out var x) ? x : null);
            var hit = res.PaymentTokens?.FirstOrDefault(t => t.PaymentSource?.Card?.LastDigits == last4 && t.PaymentSource.Card.Expiry == card.Expiry);
            if (hit is not null) return hit;
            if (page >= (res.TotalPages ?? 1)) break;
        }
        return null;
    }

    public Task DeleteAsync(string buyerId, string id)
    {
        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;
        return _locks.RunAsync("pm:" + buyerId, async () =>
        {
            var m = await GetOwnedAsync(buyerId, id, ct);
            try
            {
                // 404 is not a declared status for this operation: it arrives as the raw fallback.
                await PayPalGateway.Tokens<bool, DeletePaymentTokenError>("DeletePaymentToken", _log,
                    async () => { await _paypal.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = m.PayPalTokenId }, cancellationToken: ct); return true; },
                    e => e.TryGetErrorPaymentMethodTokens(out var x) ? x : null);
            }
            catch (PayPalCallException ex) when (ex.IsNotFound) { /* already gone at PayPal: same outcome */ }
            catch (PayPalCallException ex)
            {
                throw new PaymentProblem(502, "paypal_error", "PayPal could not remove the card; it is still saved. Please retry.", ex);
            }
            _db.SavedPaymentMethods.Remove(m);
            await _db.SaveChangesAsync(ct);
            return true;
        });
    }

    internal static string Hex(string s, int len) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).Substring(0, len).ToLowerInvariant();
}
