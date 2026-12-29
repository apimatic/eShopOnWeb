using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Requests.Vault;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public sealed class CardInput
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    /// <summary>YYYY-MM</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }

    // Card data must never reach a log through ToString().
    public override string ToString() => "CardInput(redacted)";

    public void Validate()
    {
        var digits = (Number ?? "").Replace(" ", "").Replace("-", "");
        if (digits.Length is < 12 or > 19 || !digits.All(char.IsDigit)) throw PaymentException.BadRequest("Card number is invalid.");
        if (string.IsNullOrWhiteSpace(Expiry) || !System.Text.RegularExpressions.Regex.IsMatch(Expiry, @"^\d{4}-(0[1-9]|1[0-2])$"))
            throw PaymentException.BadRequest("Card expiry must be formatted YYYY-MM.");
        Number = digits;
    }
}

public sealed record SavedCardView(string PaymentMethodId, string? Brand, string? Last4, string? Expiry, string? CardholderName, string Description);

public class PaymentMethodService
{
    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _paypal;
    private readonly PayPalKeyedLock _lock;
    private readonly ILogger<PaymentMethodService> _log;

    public PaymentMethodService(CatalogContext db, PayPalServerSdkClient paypal, PayPalKeyedLock @lock, ILogger<PaymentMethodService> log)
    {
        _db = db; _paypal = paypal; _lock = @lock; _log = log;
    }

    public static string MerchantCustomerId(string buyerId) =>
        "eshop-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(buyerId)))[..24].ToLowerInvariant();

    public static SavedCardView ToView(SavedPaymentMethod m) =>
        new(m.Id, m.Brand, m.Last4, m.Expiry, m.CardholderName,
            $"{m.Brand ?? "Card"} ending {m.Last4}" + (m.Expiry is null ? "" : $", expires {m.Expiry}"));

    public async Task<SavedCardView> SaveAsync(string buyerId, CardInput card, string? idempotencyKey)
    {
        card.Validate();
        var customerId = MerchantCustomerId(buyerId);
        var key = string.IsNullOrWhiteSpace(idempotencyKey) ? Guid.NewGuid().ToString("N") : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(idempotencyKey)))[..32];
        var requestId = $"eshop-vault-{customerId}-{key}";

        return await _lock.RunAsync($"vault:{buyerId}", async () =>
        {
            var request = new CreatePaymentTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new PaymentTokenRequest
                {
                    Customer = new Customer { MerchantCustomerId = customerId },
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Card = new PaymentTokenRequestCard
                        {
                            Name = card.Name, Number = card.Number, Expiry = card.Expiry, SecurityCode = card.SecurityCode
                        }
                    }
                }
            };

            PaymentTokenResponse token;
            try { token = await PayPalCall.Replay(() => Create(request)); }
            catch (PayPalRefusedException ex) { throw PayPalCall.ToPayment(ex, "save this card"); }

            if (string.IsNullOrEmpty(token.Id)) throw new PaymentException(502, "paypal_no_token", "PayPal did not return a saved-card id.");

            var existing = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.BuyerId == buyerId && m.VaultId == token.Id);
            if (existing is not null) return ToView(existing);

            var c = token.PaymentSource?.Card;
            var row = new SavedPaymentMethod
            {
                BuyerId = buyerId,
                VaultId = token.Id!,
                Brand = c?.Brand?.Value,
                Last4 = c?.LastDigits ?? card.Number![^4..],
                Expiry = c?.Expiry ?? card.Expiry,
                CardholderName = c?.Name ?? card.Name,
            };
            _db.SavedPaymentMethods.Add(row);
            await _db.SaveChangesAsync();
            _log.LogInformation("Saved payment method {PaymentMethodId} for buyer (vault id ending {VaultSuffix})", row.Id, row.VaultId[^4..]);
            return ToView(row);
        });
    }

    private Task<PaymentTokenResponse> Create(CreatePaymentTokenRequest request) =>
        PayPalCall.RunVault<PaymentTokenResponse, CreatePaymentTokenError>(
            () => _paypal.Vault.CreatePaymentToken(request),
            e => e.TryGetErrorPaymentMethodTokens(out var x) ? x : null);

    public async Task<SavedCardView[]> ListAsync(string buyerId) =>
        (await _db.SavedPaymentMethods.AsNoTracking().Where(m => m.BuyerId == buyerId).OrderBy(m => m.CreatedAt).ToListAsync())
        .Select(ToView).ToArray();

    public async Task DeleteAsync(string buyerId, string paymentMethodId)
    {
        await _lock.RunAsync($"vault:{buyerId}", async () =>
        {
            var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.Id == paymentMethodId && m.BuyerId == buyerId);
            if (row is null) throw PaymentException.NotFound("Saved card");

            try
            {
                await PayPalCall.RunVault<bool, DeletePaymentTokenError>(async () =>
                {
                    await _paypal.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = row.VaultId });
                    return true;
                }, e => e.TryGetErrorPaymentMethodTokens(out var x) ? x : null);
            }
            catch (PayPalRefusedException ex) when (ex.Failure.Status == 404) { /* already gone at PayPal */ }
            catch (PayPalRefusedException ex) { throw PayPalCall.ToPayment(ex, "remove this card"); }
            catch (PayPalUnknownOutcomeException ex)
            {
                throw new PaymentException(502, "unknown_outcome", "PayPal did not answer; repeat the request to settle it.", ex);
            }

            _db.SavedPaymentMethods.Remove(row);
            await _db.SaveChangesAsync();
            return true;
        });
    }
}
