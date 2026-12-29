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

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Saved cards: vaulted at PayPal, owned by the shopper who saved them. Only brand/last digits/expiry are stored.</summary>
public sealed class PaymentMethodService
{
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(60);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly Turns _turns;
    private readonly ILogger<PaymentMethodService> _log;

    public PaymentMethodService(CatalogContext db, PayPalGateway paypal, Turns turns, ILogger<PaymentMethodService> log)
    {
        _db = db;
        _paypal = paypal;
        _turns = turns;
        _log = log;
    }

    public async Task<SavedCardView> SaveAsync(string ownerId, CardDto? dto)
    {
        var card = CardValidation.Validate(dto);
        using var cts = new CancellationTokenSource(WriteBudget);
        var ct = cts.Token;
        var customerId = CustomerId(ownerId);

        TokenResult token;
        try
        {
            // Saving another card is a new act every time: no read in front of the write, sent once.
            token = await _paypal.SaveCardAsync(card, customerId, $"eshop-pm-{Guid.NewGuid():N}", ct);
        }
        catch (PaymentException ex) when (ex.OutcomeUnknown)
        {
            // The save may have landed: look for a token of this customer we do not know yet that matches this card.
            var (tokens, _) = await _paypal.ListTokensAsync(customerId, ct);
            var known = await _db.SavedPaymentMethods.Where(s => s.OwnerId == ownerId).Select(s => s.VaultId).ToListAsync(ct);
            var last4 = card.Number[^4..];
            token = tokens.FirstOrDefault(t => !known.Contains(t.VaultId) && t.LastDigits == last4 && t.Expiry == card.Expiry) ?? throw ex;
        }

        if (string.IsNullOrEmpty(token.VaultId)) throw new PaymentException(502, "PayPal did not return a vault id for the card.");

        var row = new SavedPaymentMethod
        {
            OwnerId = ownerId,
            VaultId = token.VaultId,
            Brand = token.Brand,
            LastDigits = token.LastDigits ?? card.Number[^4..],
            Expiry = token.Expiry ?? card.Expiry,
            CardholderName = token.Name ?? card.Name,
        };
        _db.SavedPaymentMethods.Add(row);
        await _db.SaveChangesAsync(CancellationToken.None);
        _log.LogInformation("Saved card {PaymentMethodId} for a shopper (vault {Vault}).", row.Id, row.VaultId);
        return ToView(row);
    }

    public async Task<IReadOnlyList<SavedCardView>> ListAsync(string ownerId, CancellationToken ct)
        => (await _db.SavedPaymentMethods.Where(s => s.OwnerId == ownerId && s.DeletedAt == null).OrderBy(s => s.Id).ToListAsync(ct))
            .Select(ToView).ToList();

    public Task<bool> DeleteAsync(string ownerId, int id)
        => _turns.TakeAsync($"pm:{ownerId}", async () =>
        {
            using var cts = new CancellationTokenSource(WriteBudget);
            var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.Id == id && s.OwnerId == ownerId, cts.Token)
                ?? throw PaymentException.NotFound("Saved payment method");
            if (row.DeletedAt is not null) return true;   // already removed: the state the caller asked for

            await _paypal.DeleteTokenAsync(row.VaultId, cts.Token);
            row.DeletedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(CancellationToken.None);
            _log.LogInformation("Deleted saved card {PaymentMethodId}.", id);
            return true;
        });

    /// <summary>PayPal customer.id on create is limited to 22 chars of [0-9a-zA-Z_-]; derive one from the owner without exposing it.</summary>
    private static string CustomerId(string ownerId)
        => "eshop" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ownerId)))[..16].ToLowerInvariant();

    private static SavedCardView ToView(SavedPaymentMethod s)
        => new(s.Id, s.Brand, s.LastDigits, s.Expiry, s.CardholderName,
            $"{(s.Brand ?? "Card")} ending {s.LastDigits}{(s.Expiry is null ? "" : ", expires " + s.Expiry)}");
}
