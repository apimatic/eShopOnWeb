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

public sealed record SavedCardView(string PaymentMethodId, string? Brand, string? LastDigits, string? Expiry, string Description,
    DateTimeOffset CreatedAt);

/// <summary>Vaults cards at PayPal for a shopper. Only PayPal's token id and display data reach the database.</summary>
public class SavedCardService
{
    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly PaymentTurns _turns;
    private readonly ILogger<SavedCardService> _logger;

    public SavedCardService(CatalogContext db, PayPalGateway paypal, PaymentTurns turns, ILogger<SavedCardService> logger)
    {
        _db = db;
        _paypal = paypal;
        _turns = turns;
        _logger = logger;
    }

    public async Task<SavedCardView> SaveAsync(string buyer, CardInput card, CancellationToken ct)
    {
        var problem = card.Validate();
        if (problem is not null) throw new PaymentException(400, "invalid_request", problem);

        // Saving another card is a new act every time: a fresh attempt id, hence fresh PayPal request ids.
        var attemptId = Guid.NewGuid().ToString("N");
        var customer = "eshop-" + Hash(buyer)[..24];
        var vaulted = await _paypal.SaveCardAsync(attemptId, customer, card, ct);

        var row = new SavedCard
        {
            BuyerId = buyer,
            PayPalTokenId = vaulted.TokenId,
            Brand = vaulted.Brand,
            LastDigits = vaulted.LastDigits ?? Last4(card.NormalizedNumber),
            Expiry = vaulted.Expiry ?? card.Expiry,
        };
        _db.SavedCards.Add(row);
        await _db.SaveChangesAsync(CancellationToken.None);   // PayPal already holds the token
        _logger.LogInformation("Saved card {PaymentMethodId} ({Brand} ending {Last4})", row.PublicId, row.Brand, row.LastDigits);
        return ToView(row);
    }

    public async Task<IReadOnlyList<SavedCardView>> ListAsync(string buyer, CancellationToken ct)
    {
        var rows = await _db.SavedCards.Where(c => c.BuyerId == buyer && !c.IsDeleted).OrderBy(c => c.Id).ToListAsync(ct);
        return rows.Select(ToView).ToList();
    }

    public Task DeleteAsync(string buyer, string paymentMethodId, CancellationToken ct) =>
        _turns.Take($"card:{paymentMethodId}", async () =>
        {
            var row = await _db.SavedCards.FirstOrDefaultAsync(c => c.PublicId == paymentMethodId && c.BuyerId == buyer, ct)
                      ?? throw PaymentException.NotFound("Saved card");
            if (row.IsDeleted) return true;   // already in the requested state
            await _paypal.DeleteCardAsync(row.PayPalTokenId, ct);
            row.IsDeleted = true;
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Deleted saved card {PaymentMethodId}", row.PublicId);
            return true;
        }, ct);

    private static string Last4(string number) => number.Length >= 4 ? number[^4..] : number;

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    private static SavedCardView ToView(SavedCard c) => new(c.PublicId, c.Brand, c.LastDigits, c.Expiry,
        $"{c.Brand ?? "Card"} ending in {c.LastDigits}" + (c.Expiry is null ? "" : $", expires {c.Expiry}"), c.CreatedAt);
}
