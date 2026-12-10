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

public sealed record SavedCardView(string PaymentMethodId, string Brand, string Last4, string Expiry, DateTimeOffset CreatedAt)
{
    public string Description => $"{Brand} ending {Last4}, expires {Expiry}";
}

/// <summary>Saved cards: owned by the shopper who saved them, held at PayPal's vault, described here only by safe attributes.</summary>
public class PaymentMethodService
{
    private readonly CatalogContext _db;
    private readonly IPayPalGateway _paypal;
    private readonly ILogger<PaymentMethodService> _logger;

    public PaymentMethodService(CatalogContext db, IPayPalGateway paypal, ILogger<PaymentMethodService> logger)
    {
        _db = db;
        _paypal = paypal;
        _logger = logger;
    }

    public async Task<SavedCardView> SaveAsync(string owner, CardInput card, string? clientRequestId, CancellationToken ct)
    {
        var key = string.IsNullOrWhiteSpace(clientRequestId) ? Guid.NewGuid().ToString("N") : clientRequestId.Trim();
        if (key.Length > 100) throw PaymentException.BadRequest("idempotencyKey must be at most 100 characters.");

        var claim = new SavedCardClaim { Owner = owner, ClientRequestId = key, PaymentMethodId = Guid.NewGuid().ToString("N") };
        if (!await ClaimStore.TryClaimAsync(_db, claim, ct))
        {
            claim = await _db.SavedCardClaims.AsNoTracking().FirstAsync(c => c.Owner == owner && c.ClientRequestId == key, ct);
            var existing = await _db.SavedCards.AsNoTracking().FirstOrDefaultAsync(c => c.Id == claim.PaymentMethodId && c.Owner == owner, ct);
            if (existing is not null) return ToView(existing);
            // No stored card: an earlier attempt's outcome is unknown. Replay with the same PayPal request ids.
        }

        SavedCardResult saved;
        try
        {
            saved = await _paypal.SaveCardAsync(card, CustomerId(owner), $"eshop-card-{claim.PaymentMethodId}", ct);
        }
        catch (PayPalGatewayException ex)
        {
            // Unknown outcome: keep the claim, the caller repeats the request with the same key to settle it.
            if (!ex.IsUnknownOutcome)
            {
                var tracked = await _db.SavedCardClaims.FirstOrDefaultAsync(c => c.Owner == owner && c.ClientRequestId == key, ct);
                if (tracked is not null) await ClaimStore.ReleaseAsync(_db, ct, tracked);
            }
            throw PaymentException.From(ex);
        }

        var row = new SavedCard
        {
            Id = claim.PaymentMethodId,
            Owner = owner,
            PayPalTokenId = saved.TokenId,
            Brand = saved.Brand,
            Last4 = saved.Last4,
            Expiry = saved.Expiry
        };
        if (!await ClaimStore.TryClaimAsync(_db, row, ct))
        {
            // A concurrent replay already stored it.
            row = await _db.SavedCards.AsNoTracking().FirstAsync(c => c.Id == claim.PaymentMethodId, ct);
            return ToView(row);
        }
        var done = await _db.SavedCardClaims.FirstAsync(c => c.Owner == owner && c.ClientRequestId == key, ct);
        done.Completed = true;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Saved card {PaymentMethodId} stored for a shopper", row.Id);
        return ToView(row);
    }

    public async Task<IReadOnlyList<SavedCardView>> ListAsync(string owner, CancellationToken ct)
    {
        var cards = await _db.SavedCards.AsNoTracking().Where(c => c.Owner == owner).ToListAsync(ct);
        return cards.OrderBy(c => c.CreatedAt).Select(ToView).ToList();
    }

    public async Task DeleteAsync(string owner, string paymentMethodId, CancellationToken ct)
    {
        var card = await _db.SavedCards.FirstOrDefaultAsync(c => c.Id == paymentMethodId && c.Owner == owner, ct)
                   ?? throw PaymentException.NotFound("Saved card");
        try
        {
            await _paypal.DeleteSavedCardAsync(card.PayPalTokenId, ct);
        }
        catch (PayPalGatewayException ex)
        {
            throw PaymentException.From(ex);
        }
        _db.SavedCards.Remove(card);
        await _db.SaveChangesAsync(ct);
    }

    public Task<SavedCard?> FindOwnedAsync(string owner, string paymentMethodId, CancellationToken ct) =>
        _db.SavedCards.AsNoTracking().FirstOrDefaultAsync(c => c.Id == paymentMethodId && c.Owner == owner, ct);

    private static SavedCardView ToView(SavedCard c) => new(c.Id, c.Brand, c.Last4, c.Expiry, c.CreatedAt);

    /// <summary>PayPal customer ids are 7-36 chars of [0-9a-zA-Z_-]; a username is not valid, so use a stable digest.</summary>
    private static string CustomerId(string owner)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("eshop-customer:" + owner.ToLowerInvariant()));
        return "c" + Convert.ToHexString(hash)[..32].ToLowerInvariant();
    }
}
