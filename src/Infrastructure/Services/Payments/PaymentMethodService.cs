using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.Infrastructure.Services.Payments;

public class PaymentMethodService : IPaymentMethodService
{
    private readonly CatalogContext _context;
    private readonly IPayPalClient _payPal;

    public PaymentMethodService(CatalogContext context, IPayPalClient payPal)
    {
        _context = context;
        _payPal = payPal;
    }

    public async Task<PaymentMethod> SaveCardAsync(string ownerId, PayPalCardDetails card, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "A signed-in shopper is required to save a card.");
        }

        var normalized = CardInputValidator.Normalize(card);
        var requestId = $"eshop-card-{Guid.NewGuid():N}";

        PayPalPaymentToken token;
        try
        {
            token = await _payPal.SaveCardAsync(normalized, requestId, cancellationToken);
        }
        catch (PayPalPayerActionRequiredException ex)
        {
            throw new PaymentOperationException(409, "PAYER_ACTION_REQUIRED", ex.Message);
        }
        catch (PayPalApiException ex) when (ex.StatusCode is 400 or 422)
        {
            throw new PaymentOperationException(
                422,
                "CARD_SAVE_FAILED",
                $"PayPal could not save the card: {FormatPayPalError(ex)}");
        }
        catch (PayPalApiException ex)
        {
            throw new PaymentOperationException(
                502,
                "PAYPAL_ERROR",
                $"PayPal could not save the card: {FormatPayPalError(ex)}");
        }

        if (string.IsNullOrWhiteSpace(token.VaultId))
        {
            throw new PaymentOperationException(502, "PAYPAL_ERROR", "PayPal did not return a payment token identifier.");
        }

        var entity = new PaymentMethod(
            ownerId,
            token.VaultId,
            string.IsNullOrWhiteSpace(token.Brand) ? CardInputValidator.DetectBrand(normalized.Number) : token.Brand,
            string.IsNullOrWhiteSpace(token.Last4) ? CardInputValidator.Last4(normalized.Number) : token.Last4,
            string.IsNullOrWhiteSpace(token.Expiry) ? normalized.Expiry : token.Expiry,
            string.IsNullOrWhiteSpace(token.CardholderName) ? normalized.Name : token.CardholderName);

        _context.PaymentMethods.Add(entity);
        await _context.SaveChangesAsync(cancellationToken);
        return entity;
    }

    public async Task<IReadOnlyList<PaymentMethod>> ListAsync(string ownerId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "A signed-in shopper is required.");
        }

        return await _context.PaymentMethods
            .Where(p => p.OwnerId == ownerId && !p.IsDeleted)
            .OrderByDescending(p => p.CreatedAt)
            .ToListAsync(cancellationToken);
    }

    public async Task<PaymentMethod> DeleteAsync(string ownerId, int paymentMethodId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "A signed-in shopper is required.");
        }

        using var _ = await PaymentLock.AcquireAsync($"payment-method:{ownerId}:{paymentMethodId}", cancellationToken);

        var paymentMethod = await _context.PaymentMethods
            .FirstOrDefaultAsync(p => p.Id == paymentMethodId && p.OwnerId == ownerId && !p.IsDeleted, cancellationToken);
        if (paymentMethod is null)
        {
            throw new PaymentOperationException(404, "PAYMENT_METHOD_NOT_FOUND", $"Saved payment method {paymentMethodId} was not found.");
        }

        try
        {
            await _payPal.DeletePaymentTokenAsync(paymentMethod.VaultId, cancellationToken);
        }
        catch (PayPalApiException ex) when (ex.StatusCode == 404)
        {
        }
        catch (PayPalApiException ex)
        {
            throw new PaymentOperationException(
                502,
                "PAYPAL_ERROR",
                $"PayPal could not delete the saved card: {FormatPayPalError(ex)}");
        }

        paymentMethod.MarkDeleted();
        await _context.SaveChangesAsync(cancellationToken);
        return paymentMethod;
    }

    private static string FormatPayPalError(PayPalApiException ex)
    {
        var detail = string.IsNullOrWhiteSpace(ex.CombinedDetail) ? string.Empty : $" ({ex.CombinedDetail})";
        var debug = string.IsNullOrWhiteSpace(ex.DebugId) ? string.Empty : $" [debug_id {ex.DebugId}]";
        return $"{ex.ErrorName}: {ex.Message}{detail}{debug}";
    }
}
