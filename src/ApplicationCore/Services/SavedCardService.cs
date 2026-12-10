using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.ApplicationCore.Specifications;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Saved cards: the card itself is vaulted at the payment provider; this app keeps only the vault reference, brand,
/// last digits and expiry, scoped to the shopper who saved it.
/// </summary>
public class SavedCardService
{
    private static readonly TimeSpan OperationLease = TimeSpan.FromMinutes(2);

    /// <summary>How long the provider remembers a vaulting idempotency key; after that an unsettled save is abandoned.</summary>
    private static readonly TimeSpan PendingSaveHorizon = TimeSpan.FromHours(3);

    private readonly IRepository<Buyer> _buyers;
    private readonly IPaymentGateway _gateway;
    private readonly IPaymentClaimStore _claims;
    private readonly IAppLogger<SavedCardService> _logger;

    public SavedCardService(IRepository<Buyer> buyers, IPaymentGateway gateway, IPaymentClaimStore claims, IAppLogger<SavedCardService> logger)
    {
        _buyers = buyers;
        _gateway = gateway;
        _claims = claims;
        _logger = logger;
    }

    public async Task<PaymentMethod> SaveCardAsync(string buyerId, CardDetails card, CancellationToken ct)
    {
        PaymentInputValidator.Validate(card);

        // One save per shopper at a time: a double-click cannot vault the same card twice.
        await using var claim = await _claims.AcquireAsync($"save-card:{buyerId}", OperationLease,
            "A card is already being saved for you. Retry shortly.", ct);

        var buyer = await _buyers.FirstOrDefaultAsync(new BuyerWithPaymentMethodsSpec(buyerId), ct);
        if (buyer is null)
        {
            buyer = await _buyers.AddAsync(new Buyer(buyerId), ct);
        }

        var requestId = Guid.NewGuid().ToString("N");
        var method = buyer.AddPendingPaymentMethod(card.LastDigits, card.Expiry, requestId);
        await _buyers.SaveChangesAsync(ct);

        VaultedCard vaulted;
        try
        {
            vaulted = await _gateway.VaultCardAsync(card, buyer.ProviderCustomerId, requestId, ct);
        }
        catch (PaymentProviderException ex) when (ex.Failure == PaymentProviderFailure.Rejected)
        {
            method.MarkFailed();
            await _buyers.SaveChangesAsync(CancellationToken.None);
            throw new PaymentValidationException($"PayPal did not save the card: {ex.Message}");
        }
        catch (PaymentProviderException)
        {
            // May have been vaulted: the row stays Pending and is settled when the shopper lists their cards.
            await _buyers.SaveChangesAsync(CancellationToken.None);
            throw;
        }

        buyer.SetProviderCustomerId(vaulted.CustomerId);
        method.Activate(vaulted.TokenId, vaulted.Brand, vaulted.LastDigits, vaulted.Expiry);
        await _buyers.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Buyer {BuyerId} saved card {PaymentMethodId} ({Alias})", buyerId, method.Id, method.Alias ?? "-");
        return method;
    }

    public async Task<IReadOnlyList<PaymentMethod>> ListCardsAsync(string buyerId, CancellationToken ct)
    {
        var buyer = await _buyers.FirstOrDefaultAsync(new BuyerWithPaymentMethodsSpec(buyerId), ct);
        if (buyer is null)
        {
            return Array.Empty<PaymentMethod>();
        }

        await SettlePendingSavesAsync(buyer, ct);

        return buyer.PaymentMethods
            .Where(m => m.Status is PaymentMethodStatus.Active or PaymentMethodStatus.Pending)
            .OrderBy(m => m.CreatedAt)
            .ToList();
    }

    public async Task DeleteCardAsync(string buyerId, int paymentMethodId, CancellationToken ct)
    {
        await using var claim = await _claims.AcquireAsync($"delete-card:{paymentMethodId}", OperationLease,
            "This card is already being removed. Retry shortly.", ct);

        var buyer = await _buyers.FirstOrDefaultAsync(new BuyerWithPaymentMethodsSpec(buyerId), ct);
        var method = buyer?.PaymentMethods.FirstOrDefault(m =>
            m.Id == paymentMethodId && m.Status is PaymentMethodStatus.Active or PaymentMethodStatus.Deleting);
        if (buyer is null || method is null || method.CardId is null)
        {
            throw new ResourceNotFoundException($"Payment method {paymentMethodId} was not found.");
        }

        if (method.Status == PaymentMethodStatus.Active)
        {
            // From here on the card is neither listed nor usable to pay.
            method.MarkDeleting();
            await _buyers.SaveChangesAsync(ct);
        }

        try
        {
            await _gateway.DeleteVaultedCardAsync(method.CardId, ct);
        }
        catch (PaymentProviderException ex) when (ex.Failure == PaymentProviderFailure.Rejected)
        {
            method.RestoreActive();
            await _buyers.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        // Any other failure leaves it Deleting (unusable); repeating the DELETE settles it.

        method.MarkDeleted();
        await _buyers.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Buyer {BuyerId} removed card {PaymentMethodId}", buyerId, paymentMethodId);
    }

    /// <summary>Settles saves whose outcome was unknown by looking for the card in the provider's vault.</summary>
    private async Task SettlePendingSavesAsync(Buyer buyer, CancellationToken ct)
    {
        var pending = buyer.PaymentMethods.Where(m => m.Status == PaymentMethodStatus.Pending).ToList();
        if (pending.Count == 0) return;

        var known = buyer.PaymentMethods.Where(m => m.CardId != null).Select(m => m.CardId!).ToHashSet();
        var changed = false;
        foreach (var method in pending)
        {
            if (buyer.ProviderCustomerId is not null && method.Last4 is not null && method.Expiry is not null)
            {
                try
                {
                    var found = await _gateway.FindVaultedCardAsync(buyer.ProviderCustomerId, method.Last4, method.Expiry, known, ct);
                    if (found is not null)
                    {
                        method.Activate(found.TokenId, found.Brand, found.LastDigits, found.Expiry);
                        known.Add(found.TokenId);
                        changed = true;
                        continue;
                    }
                }
                catch (PaymentProviderException ex)
                {
                    _logger.LogWarning("Could not settle pending card {PaymentMethodId}: {Message}", method.Id, ex.Message);
                    continue;
                }
            }

            if (DateTimeOffset.UtcNow - method.CreatedAt > PendingSaveHorizon)
            {
                method.MarkFailed();
                changed = true;
            }
        }

        if (changed)
        {
            await _buyers.SaveChangesAsync(ct);
        }
    }
}
