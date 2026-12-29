using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Specifications;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>Saving, listing and removing a shopper's cards. A card belongs to the shopper who saved it.</summary>
public class SavedCardService
{
    private readonly IRepository<SavedCard> _cards;
    private readonly IPaymentGateway _gateway;
    private readonly IKeyedTurns _turns;
    private readonly IAppLogger<SavedCardService> _logger;

    public SavedCardService(IRepository<SavedCard> cards, IPaymentGateway gateway, IKeyedTurns turns,
        IAppLogger<SavedCardService> logger)
    {
        _cards = cards;
        _gateway = gateway;
        _turns = turns;
        _logger = logger;
    }

    /// <summary>The PayPal vault customer id for a shopper: deterministic, 22 chars of [0-9a-zA-Z_-] (PayPal caps customer.id at 22).</summary>
    public static string VaultCustomerId(string ownerId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(ownerId));
        return "eshop_" + Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    public async Task<SavedCard> SaveAsync(string ownerId, CardInput card, CancellationToken ct)
    {
        CardValidation.Validate(card);
        var customerId = VaultCustomerId(ownerId);
        // Saving another card is a new act every time: no read in front of it, one request id per call.
        var requestId = "eshop-card-" + Guid.NewGuid().ToString("N");
        VaultedCard vaulted;
        try
        {
            vaulted = await _gateway.VaultCardAsync(customerId, card, requestId, ct);
        }
        catch (PaymentGatewayException ex) when (ex.Kind == GatewayFailureKind.OutcomeUnknown)
        {
            // The vault may have taken the card although we saw no answer: adopt a token we do not know yet
            // that matches what was sent, otherwise report an unknown outcome.
            var adopted = await TryAdoptAsync(ownerId, customerId, card, ct);
            if (adopted == null)
                throw PaymentErrors.From(ex);
            vaulted = adopted;
        }
        catch (PaymentGatewayException ex)
        {
            throw PaymentErrors.From(ex);
        }

        var entity = new SavedCard(ownerId, vaulted.PaymentMethodId, vaulted.Brand, vaulted.Last4, vaulted.Expiry);
        try
        {
            return await _cards.AddAsync(entity, ct);
        }
        catch
        {
            // Do not leave a card at PayPal that the shopper cannot see or remove.
            try { await _gateway.DeleteVaultedCardAsync(vaulted.PaymentMethodId, CancellationToken.None); } catch { /* best effort */ }
            throw;
        }
    }

    private async Task<VaultedCard?> TryAdoptAsync(string ownerId, string customerId, CardInput card, CancellationToken ct)
    {
        try
        {
            var known = (await _cards.ListAsync(new SavedCardsByOwnerSpec(ownerId), ct)).Select(c => c.PaymentMethodId).ToHashSet();
            var digits = new string(card.Number.Where(char.IsDigit).ToArray());
            var last4 = digits[^4..];
            var tokens = await _gateway.ListVaultedCardsAsync(customerId, ct);
            return tokens.FirstOrDefault(t => !known.Contains(t.PaymentMethodId) && t.Last4 == last4 && t.Expiry == card.Expiry);
        }
        catch (PaymentGatewayException)
        {
            return null;
        }
    }

    public Task<List<SavedCard>> ListAsync(string ownerId, CancellationToken ct) =>
        _cards.ListAsync(new SavedCardsByOwnerSpec(ownerId), ct);

    public async Task<SavedCard> GetOwnedAsync(string ownerId, string paymentMethodId, CancellationToken ct)
    {
        var card = await _cards.FirstOrDefaultAsync(new SavedCardByOwnerAndIdSpec(ownerId, paymentMethodId), ct);
        return card ?? throw PaymentException.NotFound("Saved card not found.");
    }

    public Task DeleteAsync(string ownerId, string paymentMethodId, CancellationToken ct)
    {
        return _turns.RunAsync("card:" + paymentMethodId, async () =>
        {
            var card = await GetOwnedAsync(ownerId, paymentMethodId, ct);
            try
            {
                await _gateway.DeleteVaultedCardAsync(card.PaymentMethodId, CancellationToken.None);
            }
            catch (PaymentGatewayException ex) when (ex.Kind == GatewayFailureKind.NotFound)
            {
                // already gone at PayPal: that is the answer
            }
            catch (PaymentGatewayException ex) when (ex.Kind == GatewayFailureKind.OutcomeUnknown)
            {
                VaultedCard? still;
                try { still = await _gateway.GetVaultedCardAsync(card.PaymentMethodId, ct); }
                catch (PaymentGatewayException) { throw PaymentErrors.From(ex); }
                if (still != null) throw PaymentErrors.From(ex);
            }
            catch (PaymentGatewayException ex)
            {
                throw PaymentErrors.From(ex);
            }
            await _cards.DeleteAsync(card, ct);
            _logger.LogInformation("Saved card {PaymentMethodId} removed", paymentMethodId);
            return true;
        }, ct);
    }
}
