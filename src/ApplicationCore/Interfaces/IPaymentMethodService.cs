using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IPaymentMethodService
{
    Task<SavedPaymentMethod> SaveCardAsync(string ownerId, CardDetailsInput card, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SavedPaymentMethod>> GetCardsAsync(string ownerId, CancellationToken cancellationToken = default);
    Task DeleteCardAsync(string ownerId, int paymentMethodId, CancellationToken cancellationToken = default);
}
