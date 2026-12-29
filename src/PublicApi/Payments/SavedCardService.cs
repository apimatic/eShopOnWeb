using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Saved cards: vaulted at PayPal; only the PayPal token id and a safe description live in the app's database.</summary>
public class SavedCardService
{
    private readonly CatalogContext _db;
    private readonly IPayPalGateway _paypal;
    private readonly Turns _turns;
    private readonly ILogger<SavedCardService> _logger;

    public SavedCardService(CatalogContext db, IPayPalGateway paypal, Turns turns, ILogger<SavedCardService> logger)
    {
        _db = db;
        _paypal = paypal;
        _turns = turns;
        _logger = logger;
    }

    public Task<SavedCardView> SaveAsync(string buyerId, CardRequestModel? card, CancellationToken ct)
    {
        var details = PaymentService.ValidateCard(card);
        // One save at a time per shopper, so the shopper's PayPal customer is created once.
        return _turns.Take($"cards:{buyerId}", async () =>
        {
            var customerId = await _db.ShopperVaultCustomers.Where(c => c.BuyerId == buyerId)
                .Select(c => c.PayPalCustomerId).FirstOrDefaultAsync(ct);

            VaultedCard vaulted;
            try
            {
                var outcome = await _paypal.SaveCardAsync(details, customerId, ct);
                if (outcome.PayerActionRequired || outcome.Card is null)
                    throw new PaymentApiException(422, "payer_action_required",
                        "PayPal requires the shopper to approve saving this card in a browser. This API does not support an approval round-trip.");
                vaulted = outcome.Card;
            }
            catch (PayPalGatewayException ex)
            {
                // An unknown outcome may still have vaulted the card: look for a token we do not know yet.
                var adopted = ex.Kind == PayPalFailureKind.Unknown && customerId is not null
                    ? await TryAdoptAsync(buyerId, customerId, details, ct) : null;
                if (adopted is null) throw PaymentService.MapGateway(ex, 422, "card_refused", "The card could not be saved");
                vaulted = adopted;
            }

            if (customerId is null)
            {
                _db.ShopperVaultCustomers.Add(new ShopperVaultCustomer { BuyerId = buyerId, PayPalCustomerId = vaulted.CustomerId });
            }
            var row = new SavedPaymentMethod
            {
                BuyerId = buyerId,
                PaymentTokenId = vaulted.TokenId,
                PayPalCustomerId = vaulted.CustomerId,
                Brand = vaulted.Brand,
                LastDigits = vaulted.LastDigits ?? details.Number[^4..],
                Expiry = vaulted.Expiry ?? details.Expiry
            };
            _db.SavedPaymentMethods.Add(row);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Card saved for a shopper: payment method {PaymentMethodId}", row.PaymentTokenId);
            return ToView(row);
        }, ct);
    }

    private async Task<VaultedCard?> TryAdoptAsync(string buyerId, string customerId, CardDetails card, CancellationToken ct)
    {
        try
        {
            var known = await _db.SavedPaymentMethods.Where(s => s.PayPalCustomerId == customerId).Select(s => s.PaymentTokenId).ToListAsync(ct);
            var last4 = card.Number[^4..];
            return (await _paypal.ListCardsAsync(customerId, ct))
                .FirstOrDefault(c => !known.Contains(c.TokenId) && c.LastDigits == last4 && c.Expiry == card.Expiry);
        }
        catch (PayPalGatewayException) { return null; }
    }

    public async Task<IReadOnlyList<SavedCardView>> ListAsync(string buyerId, CancellationToken ct) =>
        (await _db.SavedPaymentMethods.AsNoTracking().Where(s => s.BuyerId == buyerId && !s.Deleted)
            .OrderBy(s => s.Id).ToListAsync(ct)).Select(ToView).ToList();

    public Task DeleteAsync(string buyerId, string paymentMethodId, CancellationToken ct) =>
        _turns.Take($"cards:{buyerId}", async () =>
        {
            var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.BuyerId == buyerId && s.PaymentTokenId == paymentMethodId, ct)
                ?? throw PaymentApiException.NotFound("Saved card");
            if (row.Deleted) return true;                                 // a repeat: already deleted
            try { await _paypal.DeleteCardAsync(row.PaymentTokenId, ct); }
            catch (PayPalGatewayException ex) { throw PaymentService.MapGateway(ex, 422, "card_delete_refused", "The card could not be removed"); }
            row.Deleted = true;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Saved card {PaymentMethodId} removed", paymentMethodId);
            return true;
        }, ct);

    private static SavedCardView ToView(SavedPaymentMethod s) => new()
    {
        PaymentMethodId = s.PaymentTokenId,
        Brand = s.Brand,
        LastDigits = s.LastDigits,
        Expiry = s.Expiry,
        Description = $"{s.Brand ?? "Card"} ending {s.LastDigits}" + (s.Expiry is null ? "" : $", expires {s.Expiry}")
    };
}
