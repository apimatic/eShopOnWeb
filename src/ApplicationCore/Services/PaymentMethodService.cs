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

public class PaymentMethodService : IPaymentMethodService
{
    private readonly IRepository<PaymentMethod> _paymentMethodRepository;
    private readonly IPayPalClient _payPalClient;

    public PaymentMethodService(IRepository<PaymentMethod> paymentMethodRepository, IPayPalClient payPalClient)
    {
        _paymentMethodRepository = paymentMethodRepository;
        _payPalClient = payPalClient;
    }

    public async Task<SavedPaymentMethodResult> SaveAsync(string ownerId, PayPalCardDetails card, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentValidationException("An authenticated shopper is required.");
        }

        var normalizedCard = CardInputValidator.NormalizeAndValidate(card);
        var requestId = $"esw-vault-{Guid.NewGuid():N}";
        PayPalPaymentTokenResult token;
        try
        {
            token = await _payPalClient.CreatePaymentTokenAsync(
                PaymentHelpers.SanitizeCustomerId(ownerId),
                normalizedCard,
                requestId,
                cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw PaymentHelpers.ToProviderException(ex, "card vaulting");
        }

        if (string.IsNullOrWhiteSpace(token.Id))
        {
            throw new PaymentProviderException("PayPal did not return a saved card token identifier.");
        }

        var last4 = token.Last4 ?? normalizedCard.Number[^4..];
        var brand = token.Brand ?? string.Empty;
        var expiry = token.Expiry ?? normalizedCard.Expiry;
        var cardholderName = token.CardholderName ?? normalizedCard.Name;
        var alias = string.IsNullOrWhiteSpace(brand)
            ? $"Card ending in {last4}"
            : $"{brand} ending in {last4}";

        var paymentMethod = new PaymentMethod(
            ownerId,
            token.Id,
            last4,
            brand,
            expiry,
            cardholderName,
            alias);

        await _paymentMethodRepository.AddAsync(paymentMethod, cancellationToken);

        return Map(paymentMethod);
    }

    public async Task<IReadOnlyList<SavedPaymentMethodResult>> ListAsync(string ownerId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentValidationException("An authenticated shopper is required.");
        }

        var methods = await _paymentMethodRepository.ListAsync(new PaymentMethodsByOwnerSpecification(ownerId), cancellationToken);
        return methods.Select(Map).ToList();
    }

    public async Task<bool> DeleteAsync(string ownerId, int paymentMethodId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentValidationException("An authenticated shopper is required.");
        }

        var paymentMethod = await _paymentMethodRepository.FirstOrDefaultAsync(
            new PaymentMethodByIdAndOwnerSpecification(paymentMethodId, ownerId),
            cancellationToken);

        if (paymentMethod is null)
        {
            return false;
        }

        try
        {
            await _payPalClient.DeletePaymentTokenAsync(paymentMethod.CardId, cancellationToken);
        }
        catch (PayPalApiException ex) when (ex.StatusCode == 404)
        {
            // The card is already gone at PayPal; remove our local reference as well.
        }
        catch (PayPalApiException ex)
        {
            throw PaymentHelpers.ToProviderException(ex, "saved card deletion");
        }

        await _paymentMethodRepository.DeleteAsync(paymentMethod, cancellationToken);
        return true;
    }

    private static SavedPaymentMethodResult Map(PaymentMethod paymentMethod)
    {
        return new SavedPaymentMethodResult
        {
            PaymentMethodId = paymentMethod.Id,
            Brand = paymentMethod.Brand ?? string.Empty,
            Last4 = paymentMethod.Last4 ?? string.Empty,
            Expiry = paymentMethod.Expiry ?? string.Empty,
            CardholderName = paymentMethod.CardholderName,
            Alias = paymentMethod.Alias,
            CreatedAt = paymentMethod.CreatedAt
        };
    }
}
