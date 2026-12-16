using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IPaymentMethodService
{
    Task<SavedPaymentMethodResult> SaveAsync(string ownerId, PayPalCardDetails card, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SavedPaymentMethodResult>> ListAsync(string ownerId, CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(string ownerId, int paymentMethodId, CancellationToken cancellationToken = default);
}
