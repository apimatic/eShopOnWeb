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

namespace Microsoft.eShopWeb.PublicApi.PayPal;

public record SavedCard(string PaymentMethodId, string? Brand, string? LastDigits, string? Expiry, string? HolderName, string Description);

public class PaymentMethodService
{
    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly KeyedLock _lock;
    private readonly ILogger<PaymentMethodService> _logger;

    public PaymentMethodService(CatalogContext db, PayPalGateway paypal, KeyedLock @lock, ILogger<PaymentMethodService> logger)
    {
        _db = db;
        _paypal = paypal;
        _lock = @lock;
        _logger = logger;
    }

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    public static SavedCard ToDto(PaymentMethod m) => new(m.PublicId, m.Brand, m.LastDigits, m.Expiry, m.HolderName,
        $"{(string.IsNullOrEmpty(m.Brand) ? "Card" : m.Brand)} ending {m.LastDigits}" + (string.IsNullOrEmpty(m.Expiry) ? "" : $", expires {m.Expiry}"));

    public async Task<List<SavedCard>> ListAsync(string buyerId, CancellationToken ct)
    {
        var rows = await _db.PaymentMethods.AsNoTracking()
            .Where(p => p.BuyerId == buyerId && p.DeletedAt == null).OrderBy(p => p.Id).ToListAsync(ct);
        return rows.Select(ToDto).ToList();
    }

    /// <summary>The saved card must be the caller's and not deleted; the only way a vault id reaches an authorization.</summary>
    public async Task<PaymentMethod> ResolveOwnedAsync(string buyerId, string paymentMethodId, CancellationToken ct)
    {
        var m = await _db.PaymentMethods.FirstOrDefaultAsync(p => p.PublicId == paymentMethodId && p.BuyerId == buyerId && p.DeletedAt == null, ct);
        return m ?? throw new PaymentException(404, "PAYMENT_METHOD_NOT_FOUND", "Saved card not found.");
    }

    public Task<SavedCard> SaveAsync(string buyerId, CardInput card, CancellationToken ct) =>
        _lock.RunAsync("pm:" + buyerId, async () =>
        {
            var digits = new string(card.Number.Where(char.IsDigit).ToArray());
            if (digits.Length < 12) throw new PaymentException(400, "INVALID_CARD", "Card number is invalid.");
            var last4 = digits[^4..];
            var fingerprint = Hash($"{last4}|{card.Expiry}");

            // Same card saved again (double click): converge on the one we already hold.
            var existing = await _db.PaymentMethods.FirstOrDefaultAsync(p => p.BuyerId == buyerId && p.Fingerprint == fingerprint && p.DeletedAt == null, ct);
            if (existing is not null) return ToDto(existing);

            var generation = await _db.PaymentMethods.CountAsync(p => p.BuyerId == buyerId && p.Fingerprint == fingerprint, ct);
            var merchantCustomerId = "u" + Hash("customer|" + buyerId)[..30];
            var requestId = $"eshop-pm-{Hash(buyerId)[..16]}-{fingerprint[..16]}-{generation}";

            var token = await _paypal.CreatePaymentTokenAsync(merchantCustomerId, card with { Number = digits }, requestId);

            var row = new PaymentMethod
            {
                BuyerId = buyerId,
                VaultId = token.Id,
                PayPalCustomerId = token.CustomerId,
                MerchantCustomerId = merchantCustomerId,
                Fingerprint = fingerprint,
                Brand = token.Brand,
                LastDigits = token.LastDigits ?? last4,
                Expiry = token.Expiry ?? card.Expiry,
                HolderName = token.Name ?? card.Name,
            };
            _db.PaymentMethods.Add(row);
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Saved card {PaymentMethodId} for buyer (vault {VaultId})", row.PublicId, row.VaultId);
            return ToDto(row);
        });

    public Task DeleteAsync(string buyerId, string paymentMethodId, CancellationToken ct) =>
        _lock.RunAsync("pm:" + buyerId, async () =>
        {
            var m = await ResolveOwnedAsync(buyerId, paymentMethodId, ct);
            try
            {
                await _paypal.DeletePaymentTokenAsync(m.VaultId);
            }
            catch (PayPalRejectedException ex) when (ex.ProviderStatus == 404)
            {
                // already gone at PayPal: that is the outcome we wanted
            }
            m.DeletedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Deleted saved card {PaymentMethodId}", paymentMethodId);
            return true;
        });
}
