using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Specifications;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public enum DeleteCardOutcome
{
    Deleted,
    /// <summary>Disabled locally (not listed, not usable); PayPal's confirmation of the vault deletion is outstanding.</summary>
    Pending
}

/// <summary>
/// Saved cards: the card goes to the PayPal vault; this app keeps the vault token id plus brand / last digits /
/// expiry on the buyer's <see cref="PaymentMethod"/>. A card is only ever visible to, usable by, and deletable by
/// the buyer who saved it.
/// </summary>
public class SavedCardService
{
    private static readonly Regex ClientKeyPattern = new("^[A-Za-z0-9_.:-]{1,64}$", RegexOptions.Compiled);

    private readonly IRepository<Buyer> _buyers;
    private readonly IOperationClaimStore _claims;
    private readonly IPaymentGateway _gateway;
    private readonly TimeProvider _time;
    private readonly IAppLogger<SavedCardService> _logger;

    public SavedCardService(IRepository<Buyer> buyers, IOperationClaimStore claims, IPaymentGateway gateway, TimeProvider time,
        IAppLogger<SavedCardService> logger)
    {
        _buyers = buyers;
        _claims = claims;
        _gateway = gateway;
        _time = time;
        _logger = logger;
    }

    /// <param name="idempotencyKey">Optional client key: repeating a save under the same key returns the same card.</param>
    public async Task<(PaymentMethod Method, bool Created)> SaveCardAsync(string buyerId, CardDetails card, string? alias, string? idempotencyKey, CancellationToken ct)
    {
        CardValidation.Validate(card, _time.GetUtcNow());
        if (alias is { Length: > 50 })
            throw new PaymentValidationException("alias must be at most 50 characters.");
        if (idempotencyKey is not null && !ClientKeyPattern.IsMatch(idempotencyKey))
            throw new PaymentValidationException("The idempotency key must be 1-64 characters: letters, digits, '_', '-', '.', ':'.");

        var buyer = await GetOrCreateBuyerAsync(buyerId, ct);

        var key = idempotencyKey ?? Guid.NewGuid().ToString("N");
        var claimKey = $"vault:{buyer.Id}:{key}";
        var claim = await _claims.TryAcquireAsync(claimKey, ct);
        switch (claim.Acquisition)
        {
            case ClaimAcquisition.Busy:
                throw new PaymentConflictException("This card is already being saved.");
            case ClaimAcquisition.Completed:
                var saved = claim.Reference is not null && int.TryParse(claim.Reference, NumberStyles.Integer, CultureInfo.InvariantCulture, out var savedId)
                    ? buyer.Find(savedId) : null;
                if (saved is null || saved.Status != PaymentMethodStatus.Active)
                    throw new PaymentConflictException("This idempotency key was already used for a card that has since been removed; use a new key.");
                return (saved, false);
        }

        GatewayVaultedCard vaulted;
        try
        {
            vaulted = await _gateway.VaultCardAsync(card, buyer.PayPalCustomerId, buyer.MerchantCustomerReference,
                $"vault-{buyer.ExternalReference}-{key}", CancellationToken.None);
        }
        catch (PaymentOutcomeUnknownException)
        {
            await _claims.MarkUnknownAsync(claimKey, CancellationToken.None);
            throw new PaymentGatewayException(PaymentGatewayErrorKind.OutcomeUnknown,
                "PayPal did not confirm whether the card was saved. Repeat the request with the same Idempotency-Key header to settle it.");
        }
        catch (PaymentGatewayException)
        {
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
            throw;
        }

        var now = _time.GetUtcNow();
        buyer.AssignPayPalCustomerId(vaulted.PayPalCustomerId);
        var method = buyer.AddCard(vaulted.VaultId, vaulted.Brand, vaulted.LastDigits ?? card.LastDigits, vaulted.Expiry ?? card.Expiry, alias, now);
        await _buyers.SaveChangesAsync(CancellationToken.None);
        await _claims.CompleteAsync(claimKey, method.Id.ToString(CultureInfo.InvariantCulture), CancellationToken.None);
        _logger.LogInformation("Saved card {PaymentMethodId} ({Brand} ending {Last4}) for buyer {BuyerRef}",
            method.Id, method.CardBrand ?? "?", method.Last4 ?? "?", buyer.MerchantCustomerReference);
        return (method, true);
    }

    public async Task<IReadOnlyList<PaymentMethod>> ListAsync(string buyerId, CancellationToken ct)
    {
        var buyer = await _buyers.FirstOrDefaultAsync(new BuyerWithPaymentMethodsSpec(buyerId), ct);
        return buyer is null ? Array.Empty<PaymentMethod>() : buyer.ActivePaymentMethods.OrderBy(p => p.Id).ToList();
    }

    public async Task<DeleteCardOutcome> DeleteAsync(string buyerId, int paymentMethodId, CancellationToken ct)
    {
        var buyer = await _buyers.FirstOrDefaultAsync(new BuyerWithPaymentMethodsSpec(buyerId), ct);
        var method = buyer?.Find(paymentMethodId);
        if (buyer is null || method is null || method.Status == PaymentMethodStatus.Deleted)
            throw new PaymentNotFoundException($"Saved card {paymentMethodId} was not found.");

        var claimKey = $"card-delete:{paymentMethodId}";
        var claim = await _claims.TryAcquireAsync(claimKey, ct);
        if (claim.Acquisition == ClaimAcquisition.Busy)
            throw new PaymentConflictException($"Saved card {paymentMethodId} is already being removed.");

        // Disable first: from here on the card is neither listed nor usable to pay, whatever PayPal answers.
        method.MarkDeleting();
        await _buyers.SaveChangesAsync(CancellationToken.None);

        try
        {
            await _gateway.DeleteVaultedCardAsync(method.CardId!, CancellationToken.None);
        }
        catch (PaymentOutcomeUnknownException)
        {
            await _claims.MarkUnknownAsync(claimKey, CancellationToken.None);
            return DeleteCardOutcome.Pending;
        }
        catch (PaymentGatewayException ex)
        {
            // Keep it disabled locally; a repeat of the DELETE retries the vault deletion.
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
            _logger.LogWarning("PayPal did not delete vaulted card of payment method {PaymentMethodId}: {Reason}", paymentMethodId, ex.Message);
            throw;
        }

        method.MarkDeleted(_time.GetUtcNow());
        await _buyers.SaveChangesAsync(CancellationToken.None);
        await _claims.CompleteAsync(claimKey, null, CancellationToken.None);
        _logger.LogInformation("Removed saved card {PaymentMethodId}", paymentMethodId);
        return DeleteCardOutcome.Deleted;
    }

    private async Task<Buyer> GetOrCreateBuyerAsync(string buyerId, CancellationToken ct)
    {
        var buyer = await _buyers.FirstOrDefaultAsync(new BuyerWithPaymentMethodsSpec(buyerId), ct);
        if (buyer is not null) return buyer;

        var claimKey = $"buyer:{buyerId}";
        var claim = await _claims.TryAcquireAsync(claimKey, ct);
        if (claim.Acquisition is ClaimAcquisition.Acquired or ClaimAcquisition.TakenOver)
        {
            buyer = await _buyers.FirstOrDefaultAsync(new BuyerWithPaymentMethodsSpec(buyerId), ct);
            if (buyer is null)
            {
                buyer = new Buyer(buyerId);
                await _buyers.AddAsync(buyer, ct);
            }
            await _claims.CompleteAsync(claimKey, buyer.Id.ToString(CultureInfo.InvariantCulture), ct);
            return buyer;
        }

        // Someone else is creating this buyer right now; wait briefly for their row.
        for (var i = 0; i < 10; i++)
        {
            buyer = await _buyers.FirstOrDefaultAsync(new BuyerWithPaymentMethodsSpec(buyerId), ct);
            if (buyer is not null) return buyer;
            await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
        }
        throw new PaymentConflictException("Your account is being set up for saved cards; retry in a moment.");
    }
}
