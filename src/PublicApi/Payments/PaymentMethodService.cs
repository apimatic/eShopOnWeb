using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using PayPalServerSdk.Models;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PaymentMethodView
{
    public string PaymentMethodId { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string Description { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }

    public static PaymentMethodView From(SavedPaymentMethod m) => new()
    {
        PaymentMethodId = m.VaultId,
        Brand = m.Brand,
        Last4 = m.Last4,
        Description = $"{m.Brand ?? "Card"} ending in {m.Last4}",
        CreatedAt = m.CreatedAt,
    };
}

/// <summary>
/// Saved cards, vaulted at PayPal. The application keeps only the vault id (which is the paymentMethodId),
/// the brand and the last four digits, and the shopper that owns it.
/// </summary>
public class PaymentMethodService
{
    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly KeyedLock _locks;
    private readonly IMemoryCache _cache;
    private readonly ILogger<PaymentMethodService> _logger;

    public PaymentMethodService(CatalogContext db, PayPalGateway paypal, KeyedLock locks, IMemoryCache cache,
        ILogger<PaymentMethodService> logger)
    {
        _db = db; _paypal = paypal; _locks = locks; _cache = cache; _logger = logger;
    }

    public async Task<PaymentMethodView> SaveAsync(string buyerId, CardInput? card, string? idempotencyKey)
    {
        if (card is null) throw PaymentException.BadRequest("Card details are required.");
        var n = card.Normalize(requireSecurityCode: false);

        using var _ = await _locks.AcquireAsync($"buyer:{buyerId}");

        // A double-click replays within seconds: answer with the card just saved (provided it still exists).
        var fingerprint = "pm-save:" + Hash($"{buyerId}|{n.Number}|{n.Expiry}");
        if (_cache.TryGetValue(fingerprint, out string? recentVaultId) && recentVaultId is not null)
        {
            var recent = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.VaultId == recentVaultId && m.BuyerId == buyerId);
            if (recent is not null) return PaymentMethodView.From(recent);
        }

        var customerRow = await _db.PayPalCustomers.FirstOrDefaultAsync(c => c.BuyerId == buyerId);
        var customer = customerRow is not null
            ? new Customer { Id = customerRow.PayPalCustomerId }
            : new Customer { MerchantCustomerId = "u" + Hash(buyerId)[..20] };

        var requestId = string.IsNullOrWhiteSpace(idempotencyKey)
            ? "eshop-pm-" + Guid.NewGuid().ToString("N")
            : "eshop-pm-" + Hash($"{buyerId}|{idempotencyKey.Trim()}")[..40];

        var token = await _paypal.CreatePaymentTokenAsync(requestId, new PaymentTokenRequestCard
        {
            Name = n.Name, Number = n.Number, Expiry = n.Expiry, SecurityCode = n.SecurityCode,
            BillingAddress = card.ToAddress(),
        }, customer);

        if (string.IsNullOrEmpty(token.Id))
            throw new PaymentException(502, "vault_unreadable", "PayPal did not return a payment method id.");

        if (customerRow is null && !string.IsNullOrEmpty(token.Customer?.Id))
        {
            _db.PayPalCustomers.Add(new PayPalCustomer { BuyerId = buyerId, PayPalCustomerId = token.Customer.Id });
        }

        var saved = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.VaultId == token.Id);
        if (saved is not null && saved.BuyerId != buyerId)
            throw new PaymentException(502, "vault_conflict", "PayPal returned a payment method that belongs to another shopper.");
        if (saved is null)
        {
            var c = token.PaymentSource?.Card;
            saved = new SavedPaymentMethod
            {
                BuyerId = buyerId,
                VaultId = token.Id,
                Brand = c?.Brand?.Value ?? n.Brand,
                Last4 = c?.LastDigits ?? n.Last4,
            };
            _db.SavedPaymentMethods.Add(saved);
        }
        await _db.SaveChangesAsync();
        _cache.Set(fingerprint, saved.VaultId, TimeSpan.FromSeconds(20));
        _logger.LogInformation("Payment method {PaymentMethodId} saved", saved.VaultId);
        return PaymentMethodView.From(saved);
    }

    public async Task<IReadOnlyList<PaymentMethodView>> ListAsync(string buyerId)
    {
        var rows = await _db.SavedPaymentMethods.Where(m => m.BuyerId == buyerId).OrderBy(m => m.Id).ToListAsync();
        return rows.Select(PaymentMethodView.From).ToList();
    }

    public async Task DeleteAsync(string buyerId, string paymentMethodId)
    {
        using var _ = await _locks.AcquireAsync($"buyer:{buyerId}");
        var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.VaultId == paymentMethodId && m.BuyerId == buyerId);
        if (row is null)
            throw PaymentException.NotFound("Payment method not found.");

        try
        {
            await _paypal.DeletePaymentTokenAsync(row.VaultId);
        }
        catch (PaymentException ex) when (ex.ProviderStatus == 404)
        {
            // already gone at PayPal: that is the state we wanted
        }

        _db.SavedPaymentMethods.Remove(row);
        await _db.SaveChangesAsync();
        _logger.LogInformation("Payment method {PaymentMethodId} deleted", paymentMethodId);
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
