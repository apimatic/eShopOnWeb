using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentMethodAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Specifications;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public sealed record SaveCardOutcome(SavedPaymentMethod PaymentMethod, bool Created);

/// <summary>
/// Saves shoppers' cards in PayPal's vault and keeps only the vault token plus safe display details here.
/// </summary>
public sealed class SavedCardService
{
    private readonly IRepository<SavedPaymentMethod> _cards;
    private readonly IOperationClaimStore _claims;
    private readonly IPaymentGateway _gateway;
    private readonly TimeProvider _clock;
    private readonly IAppLogger<SavedCardService> _logger;

    public SavedCardService(IRepository<SavedPaymentMethod> cards, IOperationClaimStore claims, IPaymentGateway gateway,
        TimeProvider clock, IAppLogger<SavedCardService> logger)
    {
        _cards = cards;
        _claims = claims;
        _gateway = gateway;
        _clock = clock;
        _logger = logger;
    }

    private DateTimeOffset Now => _clock.GetUtcNow();

    public async Task<IReadOnlyList<SavedPaymentMethod>> ListAsync(string buyerId, CancellationToken cancellationToken) =>
        await _cards.ListAsync(new SavedPaymentMethodsForBuyerSpecification(buyerId), cancellationToken);

    /// <param name="idempotencyKey">Optional caller key: repeating a save under the same key returns the same card.</param>
    public async Task<SaveCardOutcome> SaveAsync(string buyerId, CardDetails card, string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        ValidateCard(card, Now);
        if (idempotencyKey is not null && (idempotencyKey.Length == 0 || idempotencyKey.Length > 200))
            throw new PaymentException(PaymentErrorCode.Validation, "The idempotency key must be 1-200 characters.");

        var keyPart = idempotencyKey is null
            ? OperationClaims.NewRequestId()
            : OperationClaims.Hash($"{buyerId}\n{idempotencyKey}");
        var claimKey = $"save-card:{OperationClaims.Hash(buyerId, 16)}:{keyPart}";

        var claimResult = await _claims.ClaimOrResumeAsync(
            new OperationClaim(claimKey, $"cards:{OperationClaims.Hash(buyerId, 16)}", "save-card", OperationClaims.NewRequestId(), null, Now),
            Now, cancellationToken);
        switch (claimResult.Outcome)
        {
            case ClaimOutcome.AlreadyCompleted:
                if (int.TryParse(claimResult.Claim.ResultReference, NumberStyles.None, CultureInfo.InvariantCulture, out var savedId))
                {
                    var saved = await _cards.FirstOrDefaultAsync(new SavedPaymentMethodByIdForBuyerSpecification(savedId, buyerId), cancellationToken);
                    if (saved is not null) return new SaveCardOutcome(saved, Created: false);
                }
                throw new PaymentException(PaymentErrorCode.InvalidState, "The card saved under this idempotency key has since been removed.");
            case ClaimOutcome.Busy:
            case ClaimOutcome.HeldByOtherOperation:
                throw new PaymentException(PaymentErrorCode.OperationInProgress, "This card is already being saved.");
        }
        var claim = claimResult.Claim;

        // Later saves of the same shopper go under the PayPal customer PayPal assigned on their first save.
        var existingCards = await _cards.ListAsync(new SavedPaymentMethodsForBuyerSpecification(buyerId, includeDeleted: true), cancellationToken);
        var customerId = existingCards.Select(c => c.ProviderCustomerId).FirstOrDefault(id => !string.IsNullOrEmpty(id));

        SavedCardResult result;
        try
        {
            result = await _gateway.SaveCardAsync(card, customerId, claim.RequestId, cancellationToken);
        }
        catch (PaymentException ex) when (ex.Code == PaymentErrorCode.OutcomeUnknown)
        {
            await _claims.MarkUnknownAsync(claim, CancellationToken.None);
            throw;
        }
        catch (PaymentException)
        {
            await _claims.ReleaseAsync(claim, CancellationToken.None);
            throw;
        }

        var entity = new SavedPaymentMethod(buyerId, result.TokenId, result.CustomerId ?? customerId,
            result.Brand, result.LastDigits ?? card.LastDigits, result.Expiry ?? card.Expiry, Now);
        await _cards.AddAsync(entity, CancellationToken.None);
        await _claims.CompleteAsync(claim, entity.Id.ToString(CultureInfo.InvariantCulture), CancellationToken.None);

        _logger.LogInformation("Saved card {PaymentMethodId} ({Brand} ending {LastDigits}) as PayPal token {TokenId}.",
            entity.Id, entity.Brand ?? "card", entity.LastDigits ?? "????", result.TokenId);
        return new SaveCardOutcome(entity, Created: true);
    }

    /// <summary>
    /// Removes a saved card. It stops being listed or usable immediately; returns false when PayPal's vault copy
    /// could not be deleted yet (a repeated DELETE retries it).
    /// </summary>
    public async Task<bool> DeleteAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken)
    {
        var card = await _cards.FirstOrDefaultAsync(new SavedPaymentMethodByIdForBuyerSpecification(paymentMethodId, buyerId), cancellationToken);
        if (card is null || (card.IsDeleted && !card.ProviderDeletionPending))
            throw new PaymentException(PaymentErrorCode.NotFound, $"Saved payment method {paymentMethodId} was not found.");

        var claimResult = await _claims.ClaimOrResumeAsync(
            new OperationClaim($"delete-card:{paymentMethodId}", $"cards:{OperationClaims.Hash(buyerId, 16)}", "delete-card",
                OperationClaims.NewRequestId(), null, Now),
            Now, cancellationToken);
        switch (claimResult.Outcome)
        {
            case ClaimOutcome.AlreadyCompleted:
                throw new PaymentException(PaymentErrorCode.NotFound, $"Saved payment method {paymentMethodId} was not found.");
            case ClaimOutcome.Busy:
            case ClaimOutcome.HeldByOtherOperation:
                throw new PaymentException(PaymentErrorCode.OperationInProgress, "This card is already being removed.");
        }
        var claim = claimResult.Claim;

        // Unusable and unlisted from this moment on, whatever happens at PayPal.
        card.MarkDeleted(Now);
        await _cards.UpdateAsync(card, CancellationToken.None);

        try
        {
            await _gateway.DeleteSavedCardAsync(card.ProviderTokenId, cancellationToken);
        }
        catch (PaymentException ex)
        {
            _logger.LogWarning("Saved card {PaymentMethodId} removed locally but PayPal token deletion failed ({Code}, debug id {DebugId}); a repeated DELETE retries it.",
                paymentMethodId, ex.Code, ex.ProviderDebugId ?? "n/a");
            await _claims.MarkUnknownAsync(claim, CancellationToken.None);
            return false;
        }

        card.MarkProviderDeleted();
        await _cards.UpdateAsync(card, CancellationToken.None);
        await _claims.CompleteAsync(claim, card.ProviderTokenId, CancellationToken.None);
        _logger.LogInformation("Saved card {PaymentMethodId} removed and its PayPal token deleted.", paymentMethodId);
        return true;
    }

    internal static void ValidateCard(CardDetails card, DateTimeOffset now)
    {
        if (card is null)
            throw new PaymentException(PaymentErrorCode.Validation, "Card details are required.");
        if (card.Number.Length is < 13 or > 19 || !card.Number.All(char.IsAsciiDigit) || !PassesLuhn(card.Number))
            throw new PaymentException(PaymentErrorCode.Validation, "The card number is not valid.");
        if (card.SecurityCode.Length is < 3 or > 4 || !card.SecurityCode.All(char.IsAsciiDigit))
            throw new PaymentException(PaymentErrorCode.Validation, "The card security code must be 3 or 4 digits.");
        if (!DateTime.TryParseExact(card.Expiry, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expiry))
            throw new PaymentException(PaymentErrorCode.Validation, "The card expiry must be in the form YYYY-MM.");
        var endOfExpiryMonth = new DateTimeOffset(expiry.Year, expiry.Month, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(1);
        if (endOfExpiryMonth <= now)
            throw new PaymentException(PaymentErrorCode.Validation, "The card has expired.");
        if (card.Name is { Length: > 300 })
            throw new PaymentException(PaymentErrorCode.Validation, "The cardholder name is too long.");
        if (card.BillingAddress is not null &&
            (card.BillingAddress.CountryCode.Length != 2 || !card.BillingAddress.CountryCode.All(char.IsAsciiLetter)))
            throw new PaymentException(PaymentErrorCode.Validation, "The billing address country code must be a 2-letter ISO code.");
    }

    private static bool PassesLuhn(string digits)
    {
        var sum = 0;
        var doubleIt = false;
        for (var i = digits.Length - 1; i >= 0; i--)
        {
            var d = digits[i] - '0';
            if (doubleIt)
            {
                d *= 2;
                if (d > 9) d -= 9;
            }
            sum += d;
            doubleIt = !doubleIt;
        }
        return sum % 10 == 0;
    }
}
