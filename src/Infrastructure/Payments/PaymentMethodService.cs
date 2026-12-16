using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PaymentMethodService : IPaymentMethodService
{
    private readonly CatalogContext _db;
    private readonly IPayPalClient _payPal;
    private readonly IOrderOperationLock _operationLock;
    private readonly ILogger<PaymentMethodService> _logger;

    public PaymentMethodService(CatalogContext db, IPayPalClient payPal, IOrderOperationLock operationLock,
        ILogger<PaymentMethodService> logger)
    {
        _db = db;
        _payPal = payPal;
        _operationLock = operationLock;
        _logger = logger;
    }

    public async Task<SavedCardView> SaveCardAsync(string ownerId, SaveCardCommand command,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentOperationException(401, "AUTHENTICATION_REQUIRED", "The caller identity is required.");
        }

        var card = PaymentInputNormalizer.NormalizeCard(command.Card);
        var requestId = "esh-save-card-" + Guid.NewGuid().ToString("N");
        var result = await _payPal.CreatePaymentTokenFromCardAsync(card, requestId, cancellationToken);

        var paymentMethod = new PaymentMethod(
            ownerId,
            result.PaymentTokenId,
            result.Last4 ?? PaymentInputNormalizer.Last4(card.Number),
            result.Brand,
            result.Expiry ?? card.Expiry,
            command.Alias);

        _db.PaymentMethods.Add(paymentMethod);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Saved PayPal payment method {PaymentMethodId} for shopper {OwnerId} ending in {Last4}",
            paymentMethod.Id, ownerId, paymentMethod.Last4);

        return ToView(paymentMethod);
    }

    public async Task<IReadOnlyList<SavedCardView>> ListCardsAsync(string ownerId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentOperationException(401, "AUTHENTICATION_REQUIRED", "The caller identity is required.");
        }

        var methods = await _db.PaymentMethods
            .Where(m => m.OwnerId == ownerId)
            .OrderByDescending(m => m.Id)
            .ToListAsync(cancellationToken);

        return methods.Select(ToView).ToList();
    }

    public async Task<bool> DeleteCardAsync(string ownerId, int paymentMethodId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentOperationException(401, "AUTHENTICATION_REQUIRED", "The caller identity is required.");
        }

        await using var _ = await _operationLock.AcquireAsync($"payment-method:{paymentMethodId}", cancellationToken);

        var paymentMethod = await _db.PaymentMethods
            .FirstOrDefaultAsync(m => m.Id == paymentMethodId && m.OwnerId == ownerId, cancellationToken);
        if (paymentMethod is null)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(paymentMethod.CardId))
        {
            await _payPal.DeletePaymentTokenAsync(paymentMethod.CardId!,
                "esh-delete-card-" + Guid.NewGuid().ToString("N"), cancellationToken);
        }

        _db.PaymentMethods.Remove(paymentMethod);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Deleted PayPal payment method {PaymentMethodId} for shopper {OwnerId}",
            paymentMethodId, ownerId);
        return true;
    }

    private static SavedCardView ToView(PaymentMethod paymentMethod)
    {
        return new SavedCardView
        {
            PaymentMethodId = paymentMethod.Id,
            Last4 = paymentMethod.Last4,
            Brand = paymentMethod.Brand,
            Expiry = paymentMethod.Expiry,
            Alias = paymentMethod.Alias,
            Description = PaymentInputNormalizer.DescribeCard(paymentMethod.Brand, paymentMethod.Last4),
            Provider = paymentMethod.Provider,
            CreatedAt = paymentMethod.CreatedAt
        };
    }
}
