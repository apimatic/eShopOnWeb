using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.PayPal;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PaymentMethodService
{
    private readonly CatalogContext _db;
    private readonly IPayPalClient _payPal;
    private readonly PaymentLockProvider _locks;
    private readonly ILogger<PaymentMethodService> _logger;

    public PaymentMethodService(CatalogContext db, IPayPalClient payPal, PaymentLockProvider locks, ILogger<PaymentMethodService> logger)
    {
        _db = db;
        _payPal = payPal;
        _locks = locks;
        _logger = logger;
    }

    public async Task<PaymentMethod> SavePaymentMethodAsync(string buyerId, PaymentCardInput? card, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentValidationException("Authenticated shopper identity is required.");
        }

        var normalized = CardInputValidator.NormalizeAndValidate(card);
        var request = new PayPalCreatePaymentTokenRequest
        {
            Customer = new PayPalCustomerRequest { MerchantCustomerId = ToMerchantCustomerId(buyerId) },
            PaymentSource = new PayPalPaymentTokenSourceRequest
            {
                Card = new PayPalVaultCardRequest
                {
                    Name = normalized.Name,
                    Number = normalized.Number,
                    Expiry = normalized.Expiry,
                    SecurityCode = normalized.SecurityCode,
                    BillingAddress = normalized.BillingAddress
                }
            }
        };

        var response = await _payPal.CreatePaymentTokenAsync(request, $"vault-{Guid.NewGuid():N}", cancellationToken);
        if (string.IsNullOrWhiteSpace(response.Id))
        {
            throw new PayPalApiException(500, "INVALID_RESPONSE", "PayPal did not return a payment token id.");
        }

        var cardResponse = response.PaymentSource?.Card;
        var brand = string.IsNullOrWhiteSpace(cardResponse?.Brand) ? "UNKNOWN" : cardResponse!.Brand!;
        var last4 = string.IsNullOrWhiteSpace(cardResponse?.LastDigits) ? CardInputValidator.MaskedLast4(normalized.Number) : cardResponse!.LastDigits!;
        var expiry = string.IsNullOrWhiteSpace(cardResponse?.Expiry) ? normalized.Expiry : cardResponse!.Expiry!;
        var cardType = cardResponse?.Type;
        var alias = $"{brand} ending in {last4}";

        var paymentMethod = new PaymentMethod(buyerId, response.Id!, last4, brand, expiry, cardType, alias);
        _db.PaymentMethods.Add(paymentMethod);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Saved payment method {PaymentMethodId} for shopper (brand {Brand}, last4 {Last4})", paymentMethod.Id, brand, last4);
        return paymentMethod;
    }

    public async Task<IReadOnlyList<PaymentMethod>> GetPaymentMethodsAsync(string buyerId, CancellationToken cancellationToken = default)
    {
        return await _db.PaymentMethods
            .Where(m => m.OwnerId == buyerId)
            .OrderByDescending(m => m.CreatedAt)
            .ThenByDescending(m => m.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task DeletePaymentMethodAsync(int paymentMethodId, string buyerId, CancellationToken cancellationToken = default)
    {
        using var _ = await _locks.AcquireAsync($"payment-method:{paymentMethodId}", cancellationToken);
        var paymentMethod = await _db.PaymentMethods
            .FirstOrDefaultAsync(m => m.Id == paymentMethodId && m.OwnerId == buyerId, cancellationToken);

        if (paymentMethod is null)
        {
            throw new PaymentNotFoundException($"Saved payment method {paymentMethodId} was not found.");
        }

        if (!string.IsNullOrWhiteSpace(paymentMethod.CardId))
        {
            try
            {
                await _payPal.DeletePaymentTokenAsync(paymentMethod.CardId!, cancellationToken);
            }
            catch (PayPalApiException ex) when (ex.StatusCode == 404)
            {
                _logger.LogInformation("PayPal vault token for payment method {PaymentMethodId} was already absent", paymentMethodId);
            }
        }

        _db.PaymentMethods.Remove(paymentMethod);
        await _db.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Deleted payment method {PaymentMethodId}", paymentMethodId);
    }

    private static string ToMerchantCustomerId(string buyerId)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(buyerId))).ToLowerInvariant();
        return "eshop-" + hash.Substring(0, 32);
    }
}
