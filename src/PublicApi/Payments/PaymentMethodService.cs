using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PaymentMethodService
{
    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly KeyedLocks _locks;
    private readonly ILogger<PaymentMethodService> _logger;

    public PaymentMethodService(CatalogContext db, PayPalGateway paypal, KeyedLocks locks, ILogger<PaymentMethodService> logger)
    {
        _db = db; _paypal = paypal; _locks = locks; _logger = logger;
    }

    /// <summary>Stable per-shopper id sent to PayPal as the merchant-side customer id (1-64 chars, no personal data).</summary>
    public static string CustomerId(string buyerId) => "eshop-" + Hash(buyerId, 24);

    public static string Hash(string value, int length) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant()[..length];

    public static PaymentMethodDto ToDto(SavedPaymentMethod m) => new(m.PublicId, m.Brand, m.Last4, m.Expiry, m.CardholderName,
        $"{(m.Brand ?? "Card")} ending in {m.Last4 ?? "????"}" + (m.Expiry is null ? "" : $", expires {m.Expiry}"), m.CreatedAt);

    public async Task<PaymentMethodDto> SaveAsync(string buyerId, CardDetails? card, string? clientKey)
    {
        if (card is null) throw new PaymentRuleException(400, "card is required.");
        if (clientKey is { Length: > 128 }) throw new PaymentRuleException(400, "idempotencyKey is too long.");
        var input = card.ToInput();

        return await _locks.RunAsync("pm:" + buyerId, async () =>
        {
            if (!string.IsNullOrEmpty(clientKey))
            {
                var existing = await _db.SavedPaymentMethods.AsNoTracking()
                    .FirstOrDefaultAsync(m => m.BuyerId == buyerId && m.ClientKey == clientKey && m.DeletedAt == null);
                if (existing is not null) return ToDto(existing);
            }

            // Real PayPal key: the shopper plus the caller's key (or a one-off id when none is given).
            var requestId = $"{_paypal.IdPrefix}-pm-{Hash(buyerId, 16)}-{(string.IsNullOrEmpty(clientKey) ? Guid.NewGuid().ToString("N") : Hash(clientKey, 32))}";
            // Reuse the PayPal customer this shopper's earlier cards were vaulted under, if any.
            var knownCustomer = await _db.SavedPaymentMethods.AsNoTracking()
                .Where(m => m.BuyerId == buyerId && m.PayPalCustomerId != null).OrderBy(m => m.Id)
                .Select(m => m.PayPalCustomerId).FirstOrDefaultAsync();
            var vaulted = await _paypal.CreateVaultTokenAsync(CustomerId(buyerId), knownCustomer, input, requestId);

            var row = new SavedPaymentMethod
            {
                BuyerId = buyerId,
                VaultTokenId = vaulted.TokenId,
                PayPalCustomerId = vaulted.CustomerId ?? knownCustomer,
                Brand = vaulted.Brand,
                Last4 = vaulted.Last4 ?? input.Number[^4..],
                Expiry = vaulted.Expiry ?? input.Expiry,
                CardholderName = vaulted.Name ?? input.Name,
                ClientKey = string.IsNullOrEmpty(clientKey) ? null : clientKey,
            };
            try
            {
                _db.SavedPaymentMethods.Add(row);
                await _db.SaveChangesAsync();
            }
            catch
            {
                // Do not leave an orphan vaulted card we have no record of.
                try { await _paypal.DeleteVaultTokenAsync(vaulted.TokenId); } catch (Exception ex) { _logger.LogError(ex, "Could not roll back vault token {TokenId}", vaulted.TokenId); }
                throw;
            }
            _logger.LogInformation("Saved payment method {PaymentMethodId} (vault token {TokenId})", row.PublicId, row.VaultTokenId);
            return ToDto(row);
        });
    }

    public async Task<List<PaymentMethodDto>> ListAsync(string buyerId)
    {
        var rows = await _db.SavedPaymentMethods.AsNoTracking()
            .Where(m => m.BuyerId == buyerId && m.DeletedAt == null)
            .OrderBy(m => m.Id).ToListAsync();
        return rows.Select(ToDto).ToList();
    }

    public async Task<bool> DeleteAsync(string buyerId, string paymentMethodId)
    {
        return await _locks.RunAsync("pm:" + buyerId, async () =>
        {
            var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.BuyerId == buyerId && m.PublicId == paymentMethodId && m.DeletedAt == null);
            if (row is null) return false;       // not this shopper's card (or already gone)
            await _paypal.DeleteVaultTokenAsync(row.VaultTokenId);
            row.DeletedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync();
            _logger.LogInformation("Deleted payment method {PaymentMethodId}", row.PublicId);
            return true;
        });
    }
}
