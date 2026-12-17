using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Payments.PayPal;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PaymentMethodService
{
    private readonly CatalogContext _context;
    private readonly IPayPalClient _payPalClient;
    private readonly ILogger<PaymentMethodService> _logger;

    public PaymentMethodService(CatalogContext context, IPayPalClient payPalClient, ILogger<PaymentMethodService> logger)
    {
        _context = context;
        _payPalClient = payPalClient;
        _logger = logger;
    }

    public async Task<SavedCardDto> SavePaymentMethodAsync(string shopperId, CardDetailsInput input, string? idempotencyKey, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(shopperId))
        {
            throw new PaymentOperationException(401, "A signed-in shopper is required.");
        }

        var card = CardValidator.Normalize(input);
        var request = new PayPalPaymentTokenRequest
        {
            Customer = new PayPalCustomerRequest
            {
                MerchantCustomerId = BuildMerchantCustomerId(shopperId)
            },
            PaymentSource = new PayPalVaultPaymentSource
            {
                Card = new PayPalVaultCardRequest
                {
                    Name = card.Name,
                    Number = card.Number,
                    Expiry = card.Expiry,
                    SecurityCode = card.SecurityCode,
                    BillingAddress = card.BillingAddress
                }
            }
        };

        var requestId = RequestIdHelper.Build("vault", string.IsNullOrWhiteSpace(idempotencyKey) ? Guid.NewGuid().ToString("N") : idempotencyKey);
        PayPalPaymentTokenResponse response;
        try
        {
            response = await _payPalClient.CreatePaymentTokenAsync(request, requestId, cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw PayPalErrorMapper.Map(ex, "save card");
        }

        if (string.IsNullOrWhiteSpace(response.Id))
        {
            throw new PaymentOperationException(502, "PayPal did not return a payment token id.", "MISSING_PAYMENT_TOKEN");
        }

        var cardResponse = response.PaymentSource?.Card;
        var method = new PaymentMethod(
            shopperId,
            "PayPal",
            response.Id,
            cardResponse?.Brand,
            cardResponse?.LastDigits,
            cardResponse?.Expiry ?? card.Expiry,
            cardResponse?.Name ?? card.Name,
            response.Customer?.Id,
            DateTimeOffset.UtcNow);

        _context.PaymentMethods.Add(method);
        await _context.SaveChangesAsync(cancellationToken);
        return ToDto(method);
    }

    public async Task<List<SavedCardDto>> ListPaymentMethodsAsync(string shopperId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(shopperId))
        {
            throw new PaymentOperationException(401, "A signed-in shopper is required.");
        }

        var methods = await _context.PaymentMethods
            .Where(m => m.ShopperId == shopperId)
            .OrderByDescending(m => m.CreatedAt)
            .ToListAsync(cancellationToken);

        return methods.Select(ToDto).ToList();
    }

    public async Task<SavedCardDto> DeletePaymentMethodAsync(string shopperId, int paymentMethodId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(shopperId))
        {
            throw new PaymentOperationException(401, "A signed-in shopper is required.");
        }

        var method = await _context.PaymentMethods
            .FirstOrDefaultAsync(m => m.Id == paymentMethodId && m.ShopperId == shopperId, cancellationToken);

        if (method == null)
        {
            throw new PaymentOperationException(404, "Saved payment method not found.");
        }

        try
        {
            await _payPalClient.DeletePaymentTokenAsync(method.ProviderTokenId, cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            _logger.LogWarning(
                "PayPal vault token deletion failed for payment method {PaymentMethodId} with {StatusCode} {ErrorName} debug_id={DebugId}; removing local reference anyway.",
                method.Id,
                ex.StatusCode,
                ex.ErrorName,
                ex.DebugId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "PayPal vault token deletion failed for payment method {PaymentMethodId}; removing local reference anyway.",
                method.Id);
        }

        var dto = ToDto(method);
        _context.PaymentMethods.Remove(method);
        await _context.SaveChangesAsync(cancellationToken);
        return dto;
    }

    private static string BuildMerchantCustomerId(string shopperId)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(shopperId.Trim().ToLowerInvariant()))).ToLowerInvariant();
        return $"esh{hash[..32]}";
    }

    private static SavedCardDto ToDto(PaymentMethod method)
    {
        return new SavedCardDto
        {
            PaymentMethodId = method.Id,
            Id = method.Id.ToString(),
            Provider = method.Provider,
            Brand = method.Brand,
            Last4 = method.Last4,
            Expiry = method.Expiry,
            CardholderName = method.CardholderName,
            Alias = method.Alias,
            CreatedAt = method.CreatedAt
        };
    }
}
