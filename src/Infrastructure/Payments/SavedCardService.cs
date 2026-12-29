using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public record SavedCardView(int PaymentMethodId, string? Brand, string? LastDigits, string? Expiry, string? CardholderName, DateTimeOffset CreatedAt);

/// <summary>Vaults cards at PayPal. The application stores only the vault reference and display data.</summary>
public class SavedCardService
{
    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly KeyedLock _locks;
    private readonly ILogger<SavedCardService> _logger;

    public SavedCardService(CatalogContext db, PayPalGateway paypal, KeyedLock locks, ILogger<SavedCardService> logger)
    {
        _db = db; _paypal = paypal; _locks = locks; _logger = logger;
    }

    public static void ValidateCard(CardInput card, bool requireSecurityCode)
    {
        var digits = Regex.Replace(card.Number ?? "", @"[\s-]", "");
        if (!Regex.IsMatch(digits, @"^\d{12,19}$")) throw new PaymentException(400, "card number is invalid.");
        if (!Regex.IsMatch(card.Expiry ?? "", @"^\d{4}-(0[1-9]|1[0-2])$")) throw new PaymentException(400, "card expiry must be YYYY-MM.");
        if (requireSecurityCode && !Regex.IsMatch(card.SecurityCode ?? "", @"^\d{3,4}$")) throw new PaymentException(400, "card securityCode must be 3 or 4 digits.");
    }

    public static CardInput Normalize(CardInput c) => c with { Number = Regex.Replace(c.Number, @"[\s-]", "") };

    private static string Sha(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    private static SavedCardView ToView(SavedPaymentMethod m) =>
        new(m.Id, m.Brand, m.LastDigits, m.Expiry, m.CardholderName, m.CreatedAt);

    public async Task<SavedCardView> SaveAsync(string buyerId, CardInput input, CancellationToken ct)
    {
        ValidateCard(input, requireSecurityCode: true);
        var card = Normalize(input);
        var last4 = card.Number[^4..];

        using var _ = await _locks.AcquireAsync("cards:" + buyerId, ct);

        // Saving the same card again is the same intent: answer with the card already saved.
        var same = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.OwnerBuyerId == buyerId && m.LastDigits == last4 && m.Expiry == card.Expiry, ct);
        if (same is not null) return ToView(same);

        var merchantCustomer = "eshop-" + Sha(buyerId)[..32];
        var requestId = "eshop-vault-" + Sha($"{buyerId}|{last4}|{card.Expiry}")[..40];
        VaultToken token;
        try
        {
            token = await _paypal.CreateVaultTokenAsync(card, merchantCustomer, requestId, ct);
            // A replay inside PayPal's key window can hand back a token that was deleted since: then save under a fresh key.
            if (await _paypal.GetVaultTokenAsync(token.Id, ct) is null)
                token = await _paypal.CreateVaultTokenAsync(card, merchantCustomer, "eshop-vault-" + Guid.NewGuid().ToString("N"), ct);
        }
        catch (PayPalCallException ex)
        {
            _logger.LogWarning("Saving a card for {Buyer} failed: {Error}", buyerId, ex.Describe());
            throw ex.ToPaymentException(ex.Definite
                ? "PayPal refused to save the card."
                : "The outcome of saving the card is unknown; repeating the same request is safe.");
        }

        var row = new SavedPaymentMethod
        {
            OwnerBuyerId = buyerId,
            VaultTokenId = token.Id,
            MerchantCustomerId = merchantCustomer,
            PaypalCustomerId = token.PaypalCustomerId,
            Brand = token.Brand,
            LastDigits = token.LastDigits ?? last4,
            Expiry = token.Expiry ?? card.Expiry,
            CardholderName = token.Name ?? card.Name,
        };
        _db.SavedPaymentMethods.Add(row);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Card saved for {Buyer}: paymentMethod={Id} vaultToken={Token}", buyerId, row.Id, row.VaultTokenId);
        return ToView(row);
    }

    public async Task<IReadOnlyList<SavedCardView>> ListAsync(string buyerId, CancellationToken ct) =>
        (await _db.SavedPaymentMethods.Where(m => m.OwnerBuyerId == buyerId).OrderBy(m => m.Id).ToListAsync(ct)).Select(ToView).ToList();

    public async Task DeleteAsync(string buyerId, int paymentMethodId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync("cards:" + buyerId, ct);
        var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.Id == paymentMethodId && m.OwnerBuyerId == buyerId, ct)
            ?? throw new PaymentException(404, "Saved card not found.");
        try
        {
            await _paypal.DeleteVaultTokenAsync(row.VaultTokenId, ct);
        }
        catch (PayPalCallException ex)
        {
            _logger.LogError("Deleting saved card {Id} failed: {Error}", paymentMethodId, ex.Describe());
            throw ex.ToPaymentException("PayPal could not remove the saved card; it is still saved.");
        }
        _db.SavedPaymentMethods.Remove(row);
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>The card must be one this app saved for THIS caller and PayPal must still list it for the customer.</summary>
    public async Task<SavedPaymentMethod> ResolveForPaymentAsync(string buyerId, int paymentMethodId, CancellationToken ct)
    {
        var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.Id == paymentMethodId && m.OwnerBuyerId == buyerId, ct)
            ?? throw new PaymentException(404, "Saved card not found.");
        try
        {
            var tokens = await _paypal.ListVaultTokensAsync(row.PaypalCustomerId ?? row.MerchantCustomerId, ct);
            _logger.LogInformation("Saved card {Id}: provider lists {Count} token(s) for the customer (provider customer id known: {Known})", paymentMethodId, tokens.Count, row.PaypalCustomerId is not null);
            // PayPal's customer listing can lag a fresh save: fall back to asking for the token itself.
            if (tokens.All(t => t.Id != row.VaultTokenId))
            {
                var direct = await _paypal.GetVaultTokenAsync(row.VaultTokenId, ct);
                if (direct is null || (row.PaypalCustomerId is not null && direct.PaypalCustomerId != row.PaypalCustomerId))
                    throw new PaymentException(404, "Saved card not found.");
            }
        }
        catch (PayPalCallException ex)
        {
            throw ex.ToPaymentException("Could not confirm the saved card with PayPal.");
        }
        return row;
    }
}
