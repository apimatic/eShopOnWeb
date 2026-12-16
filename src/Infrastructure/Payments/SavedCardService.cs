using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public interface ISavedCardService
{
    Task<SavedCardDto> SaveCardAsync(string buyerId, CardPaymentInput card, CancellationToken cancellationToken);
    Task<IReadOnlyList<SavedCardDto>> ListCardsAsync(string buyerId, CancellationToken cancellationToken);
    Task DeleteCardAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken);
}

public class SavedCardService : ISavedCardService
{
    private readonly CatalogContext _context;
    private readonly IPayPalClient _payPalClient;

    public SavedCardService(CatalogContext context, IPayPalClient payPalClient)
    {
        _context = context;
        _payPalClient = payPalClient;
    }

    public async Task<SavedCardDto> SaveCardAsync(string buyerId, CardPaymentInput card, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "An authenticated shopper identity is required.");
        }

        PaymentHelpers.ValidateCard(card);

        var normalizedNumber = PaymentHelpers.NormalizeCardNumber(card.Number);
        var normalizedExpiry = PaymentHelpers.NormalizeExpiry(card.Expiry);

        var request = new PayPalCreatePaymentTokenRequest
        {
            PaymentSource = new PayPalPaymentSource
            {
                Card = new PayPalCardRequest
                {
                    Name = card.Name.Trim(),
                    Number = normalizedNumber,
                    Expiry = normalizedExpiry,
                    SecurityCode = card.SecurityCode,
                    BillingAddress = PaymentHelpers.ToPayPalBillingAddress(card.BillingAddress)
                }
            },
            Customer = new PayPalCustomerRequest
            {
                MerchantCustomerId = PaymentHelpers.CustomerIdFor(buyerId)
            }
        };

        var response = await _payPalClient.CreatePaymentTokenAsync(request, $"vault-{Guid.NewGuid():N}", cancellationToken);
        if (string.IsNullOrWhiteSpace(response.Id))
        {
            throw new PaymentOperationException(502, "PayPal did not return a saved payment token id.");
        }

        var last4 = response.PaymentSource?.Card?.LastDigits;
        if (string.IsNullOrWhiteSpace(last4) && normalizedNumber.Length >= 4)
        {
            last4 = normalizedNumber.Substring(normalizedNumber.Length - 4);
        }

        var savedCard = new SavedCard
        {
            BuyerId = buyerId,
            PayPalVaultId = response.Id,
            PayPalCustomerId = response.Customer?.Id,
            Brand = response.PaymentSource?.Card?.Brand,
            Last4 = last4 ?? string.Empty,
            Expiry = response.PaymentSource?.Card?.Expiry ?? normalizedExpiry,
            CardholderName = response.PaymentSource?.Card?.Name ?? card.Name.Trim(),
            CreatedAt = DateTimeOffset.UtcNow
        };

        _context.SavedCards.Add(savedCard);
        await _context.SaveChangesAsync(cancellationToken);

        return ToDto(savedCard);
    }

    public async Task<IReadOnlyList<SavedCardDto>> ListCardsAsync(string buyerId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "An authenticated shopper identity is required.");
        }

        var cards = await _context.SavedCards
            .AsNoTracking()
            .Where(c => c.BuyerId == buyerId)
            .OrderByDescending(c => c.CreatedAt)
            .ToListAsync(cancellationToken);

        return cards.Select(ToDto).ToList();
    }

    public async Task DeleteCardAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "An authenticated shopper identity is required.");
        }

        var card = await _context.SavedCards
            .FirstOrDefaultAsync(c => c.Id == paymentMethodId && c.BuyerId == buyerId, cancellationToken);
        if (card is null)
        {
            throw new PaymentOperationException(404, $"Saved payment method {paymentMethodId} was not found.");
        }

        try
        {
            await _payPalClient.DeletePaymentTokenAsync(card.PayPalVaultId, cancellationToken);
        }
        catch (PayPalApiException ex) when (ex.StatusCode == 404)
        {
            // The token is already gone on PayPal's side; removing the local reference still fulfils the request.
        }

        _context.SavedCards.Remove(card);
        await _context.SaveChangesAsync(cancellationToken);
    }

    private static SavedCardDto ToDto(SavedCard card)
        => new()
        {
            PaymentMethodId = card.Id,
            Brand = card.Brand,
            Last4 = card.Last4,
            Expiry = card.Expiry,
            CardholderName = card.CardholderName,
            CreatedAt = card.CreatedAt
        };
}
