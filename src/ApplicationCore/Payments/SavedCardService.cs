using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Specifications;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

/// <summary>
/// Saved cards: the card is vaulted at PayPal; the app keeps only the vault id plus brand, last digits and
/// expiry so the shopper can recognise it. A saved card belongs to the shopper who saved it.
/// </summary>
public class SavedCardService
{
    private const string VaultCustomerKind = "vault-customer";
    private const string DeleteKind = "delete-card";

    private static readonly Regex Digits = new("^[0-9]{13,19}$", RegexOptions.Compiled);
    private static readonly Regex ExpiryFormat = new("^[0-9]{4}-(0[1-9]|1[0-2])$", RegexOptions.Compiled);
    private static readonly Regex SecurityCodeFormat = new("^[0-9]{3,4}$", RegexOptions.Compiled);
    private static readonly Regex CountryCodeFormat = new("^[A-Z]{2}$", RegexOptions.Compiled);

    private readonly IRepository<Buyer> _buyers;
    private readonly IPaymentOperationStore _claims;
    private readonly IPaymentGateway _gateway;
    private readonly TimeProvider _time;
    private readonly IAppLogger<SavedCardService> _logger;

    public SavedCardService(IRepository<Buyer> buyers, IPaymentOperationStore claims, IPaymentGateway gateway, TimeProvider time, IAppLogger<SavedCardService> logger)
    {
        _buyers = buyers;
        _claims = claims;
        _gateway = gateway;
        _time = time;
        _logger = logger;
    }

    public static string VaultCustomerClaimKey(string buyerId) => $"vault-customer:{buyerId}";
    public static string DeleteClaimKey(int paymentMethodId) => $"delete-card:{paymentMethodId}";

    /// <summary>Basic shape checks so an obviously bad card is rejected before it reaches PayPal. Never echoes the values.</summary>
    public static void ValidateCard(CardDetails card, DateTimeOffset now)
    {
        if (card is null)
        {
            throw PaymentException.Invalid("Card details are required.");
        }

        if (string.IsNullOrWhiteSpace(card.Number) || !Digits.IsMatch(card.Number))
        {
            throw PaymentException.Invalid("card.number must be 13-19 digits.");
        }

        if (string.IsNullOrWhiteSpace(card.Expiry) || !ExpiryFormat.IsMatch(card.Expiry))
        {
            throw PaymentException.Invalid("card.expiry must be YYYY-MM.");
        }

        var year = int.Parse(card.Expiry[..4], System.Globalization.CultureInfo.InvariantCulture);
        var month = int.Parse(card.Expiry[5..], System.Globalization.CultureInfo.InvariantCulture);
        if (year < now.Year || (year == now.Year && month < now.Month))
        {
            throw PaymentException.Invalid("The card has expired.");
        }

        if (card.SecurityCode is not null && !SecurityCodeFormat.IsMatch(card.SecurityCode))
        {
            throw PaymentException.Invalid("card.securityCode must be 3 or 4 digits.");
        }

        if (card.NameOnCard is { Length: > 300 })
        {
            throw PaymentException.Invalid("card.name is too long.");
        }

        if (card.BillingAddress is not null && !CountryCodeFormat.IsMatch(card.BillingAddress.CountryCode ?? string.Empty))
        {
            throw PaymentException.Invalid("card.billingAddress.countryCode must be a two-letter ISO country code (e.g. US).");
        }
    }

    public async Task<IReadOnlyList<PaymentMethod>> ListAsync(string buyerId, CancellationToken cancellationToken)
    {
        var buyer = await _buyers.FirstOrDefaultAsync(new BuyerWithPaymentMethodsSpecification(buyerId), cancellationToken);
        return buyer?.PaymentMethods.Where(p => p.IsUsable).OrderBy(p => p.Id).ToList() ?? new List<PaymentMethod>();
    }

    public async Task<PaymentMethod> SaveAsync(string buyerId, CardDetails card, string? alias, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        ValidateCard(card, now);
        if (alias is { Length: > 50 })
        {
            throw PaymentException.Invalid("alias must be at most 50 characters.");
        }

        var buyer = await _buyers.FirstOrDefaultAsync(new BuyerWithPaymentMethodsSpecification(buyerId), cancellationToken);

        // The buyer's first card creates their PayPal vault customer; claim that so two concurrent first saves
        // cannot create two PayPal customers for one shopper.
        PaymentOperation? customerClaim = null;
        string requestId = PaymentAmounts.NewKey();
        if (buyer?.PayPalCustomerId is null)
        {
            var claim = await _claims.ClaimAsync(
                new PaymentOperation(VaultCustomerClaimKey(buyerId), VaultCustomerKind, requestId, null, now),
                OrderPaymentService.ClaimStaleAfter, cancellationToken);
            switch (claim.Outcome)
            {
                case ClaimOutcome.InProgress:
                    throw PaymentException.Conflict("A card is already being saved for this shopper; retry in a moment.");
                case ClaimOutcome.AlreadySucceeded:
                    throw PaymentException.Conflict("A card was just saved for this shopper; retry to save another.");
            }

            customerClaim = claim.Operation;
            requestId = customerClaim.ProviderRequestId;
        }

        VaultedCard vaulted;
        try
        {
            vaulted = await _gateway.SaveCardAsync(card, buyer?.PayPalCustomerId, requestId, cancellationToken);
        }
        catch (Exception ex) when (ex is PaymentException { Kind: PaymentErrorKind.OutcomeUnknown } or OperationCanceledException)
        {
            if (customerClaim is not null)
            {
                customerClaim.MarkUnknown(_time.GetUtcNow());
                await _claims.SaveAsync(customerClaim, CancellationToken.None);
            }

            throw;
        }
        catch
        {
            if (customerClaim is not null)
            {
                await _claims.ReleaseAsync(customerClaim, CancellationToken.None);
            }

            throw;
        }

        if (buyer is null)
        {
            buyer = new Buyer(buyerId);
            buyer.AssignPayPalCustomerId(vaulted.CustomerId);
            buyer = await _buyers.AddAsync(buyer, cancellationToken);
        }
        else if (buyer.PayPalCustomerId is null)
        {
            buyer.AssignPayPalCustomerId(vaulted.CustomerId);
        }
        else if (!string.Equals(buyer.PayPalCustomerId, vaulted.CustomerId, StringComparison.Ordinal))
        {
            _logger.LogWarning("PayPal vaulted a card for buyer {BuyerId} under a different customer id than the one stored.", buyerId);
        }

        var paymentMethod = buyer.AddPaymentMethod(new PaymentMethod(vaulted.VaultId, alias, vaulted.Brand, vaulted.LastDigits, vaulted.Expiry, now));
        await _buyers.UpdateAsync(buyer, cancellationToken);

        if (customerClaim is not null)
        {
            customerClaim.MarkSucceeded(vaulted.CustomerId, _time.GetUtcNow());
            await _claims.SaveAsync(customerClaim, CancellationToken.None);
        }

        _logger.LogInformation("Saved card {PaymentMethodId} ({Brand} ending {Last4}) for buyer {BuyerId}.",
            paymentMethod.Id, paymentMethod.Brand ?? "card", paymentMethod.Last4 ?? "????", buyerId);
        return paymentMethod;
    }

    public async Task DeleteAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken)
    {
        var buyer = await _buyers.FirstOrDefaultAsync(new BuyerWithPaymentMethodsSpecification(buyerId), cancellationToken);
        var paymentMethod = buyer?.FindPaymentMethod(paymentMethodId)
            ?? throw PaymentException.NotFound($"Saved payment method {paymentMethodId} was not found.");

        var claim = await _claims.ClaimAsync(
            new PaymentOperation(DeleteClaimKey(paymentMethodId), DeleteKind, PaymentAmounts.NewKey(), null, _time.GetUtcNow()),
            OrderPaymentService.ClaimStaleAfter, cancellationToken);
        switch (claim.Outcome)
        {
            case ClaimOutcome.InProgress:
                throw PaymentException.Conflict($"Saved payment method {paymentMethodId} is already being removed.");
            case ClaimOutcome.AlreadySucceeded:
                throw PaymentException.NotFound($"Saved payment method {paymentMethodId} was not found.");
        }

        // Hide it and make it unusable for payments right away; it is only dropped once PayPal confirms.
        paymentMethod.MarkRemovalRequested(_time.GetUtcNow());
        await _buyers.UpdateAsync(buyer!, cancellationToken);

        try
        {
            await _gateway.DeleteCardAsync(paymentMethod.CardId!, cancellationToken);
        }
        catch (Exception ex) when (ex is PaymentException { Kind: PaymentErrorKind.OutcomeUnknown } or OperationCanceledException)
        {
            // Stays hidden and unusable; repeating the DELETE resumes and settles it.
            claim.Operation.MarkUnknown(_time.GetUtcNow());
            await _claims.SaveAsync(claim.Operation, CancellationToken.None);
            throw;
        }
        catch
        {
            paymentMethod.CancelRemoval();
            await _buyers.UpdateAsync(buyer!, CancellationToken.None);
            await _claims.ReleaseAsync(claim.Operation, CancellationToken.None);
            throw;
        }

        buyer!.RemovePaymentMethod(paymentMethod);
        await _buyers.UpdateAsync(buyer, cancellationToken);
        claim.Operation.MarkSucceeded(null, _time.GetUtcNow());
        await _claims.SaveAsync(claim.Operation, CancellationToken.None);
        _logger.LogInformation("Removed saved card {PaymentMethodId} for buyer {BuyerId}.", paymentMethodId, buyerId);
    }
}
