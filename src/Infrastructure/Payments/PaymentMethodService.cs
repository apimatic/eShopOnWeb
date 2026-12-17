using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PaymentMethodService : IPaymentMethodService
{
    private readonly CatalogContext _db;
    private readonly IPaymentGateway _gateway;
    private readonly ILogger<PaymentMethodService> _logger;

    public PaymentMethodService(CatalogContext db, IPaymentGateway gateway, ILogger<PaymentMethodService> logger)
    {
        _db = db;
        _gateway = gateway;
        _logger = logger;
    }

    public async Task<SavedPaymentMethod> SaveCardAsync(
        string ownerId,
        CardDetailsInput card,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentException(401, "A signed-in shopper is required.", "missing_identity");
        }

        var normalized = PaymentInputNormalizer.NormalizeCard(card);
        var merchantCustomerId = BuildMerchantCustomerId(ownerId);
        var requestId = $"eshop-card-{Guid.NewGuid():N}";

        PayPalPaymentTokenResult token;
        try
        {
            token = await _gateway.CreateCardTokenAsync(normalized, merchantCustomerId, requestId, cancellationToken);
        }
        catch (PaymentProviderException ex) when (ex.OutcomeUnknown)
        {
            token = await _gateway.CreateCardTokenAsync(normalized, merchantCustomerId, requestId, cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(token.Id))
        {
            throw new PaymentProviderException(502, "PayPal did not return a saved payment token id.", "missing_payment_token_id");
        }

        var last4 = !string.IsNullOrWhiteSpace(token.Last4)
            ? token.Last4
            : normalized.Number[^4..];
        var saved = new SavedPaymentMethod(
            ownerId,
            token.Id!,
            token.Brand ?? normalized.Brand,
            last4,
            token.Expiry ?? normalized.Expiry,
            token.CardholderName ?? normalized.Name);

        _db.SavedPaymentMethods.Add(saved);
        await _db.SaveChangesAsync(cancellationToken);
        _logger.LogInformation(
            "Saved payment method {PaymentMethodId} ({Brand} ending {Last4}) for shopper {OwnerId}.",
            saved.Id,
            saved.Brand,
            saved.Last4,
            ownerId);
        return saved;
    }

    public async Task<IReadOnlyList<SavedPaymentMethod>> GetCardsAsync(
        string ownerId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentException(401, "A signed-in shopper is required.", "missing_identity");
        }

        return await _db.SavedPaymentMethods
            .Where(s => s.OwnerId == ownerId)
            .OrderByDescending(s => s.CreatedAt)
            .ToListAsync(cancellationToken);
    }

    public async Task DeleteCardAsync(
        string ownerId,
        int paymentMethodId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentException(401, "A signed-in shopper is required.", "missing_identity");
        }

        var saved = await _db.SavedPaymentMethods.FirstOrDefaultAsync(
            s => s.Id == paymentMethodId && s.OwnerId == ownerId,
            cancellationToken);
        if (saved is null)
        {
            throw new PaymentException(404, "Saved payment method not found.", "payment_method_not_found");
        }

        await _gateway.DeleteCardTokenAsync(saved.PayPalPaymentTokenId, cancellationToken);
        _db.SavedPaymentMethods.Remove(saved);
        await _db.SaveChangesAsync(cancellationToken);
        _logger.LogInformation(
            "Deleted saved payment method {PaymentMethodId} for shopper {OwnerId}.",
            paymentMethodId,
            ownerId);
    }

    private static string BuildMerchantCustomerId(string ownerId)
    {
        if (ownerId.Length <= 64)
        {
            return ownerId;
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ownerId))).ToLowerInvariant();
        return hash[..32];
    }
}
