using System;
using System.Collections.Generic;
using System.Linq;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

public class Buyer : BaseEntity, IAggregateRoot
{
    public string IdentityGuid { get; private set; }

    /// <summary>
    /// The customer id the payment provider assigned to this shopper when their first card was vaulted.
    /// Later cards are vaulted under the same customer.
    /// </summary>
    public string? ProviderCustomerId { get; private set; }

    private List<PaymentMethod> _paymentMethods = new List<PaymentMethod>();

    public IEnumerable<PaymentMethod> PaymentMethods => _paymentMethods.AsReadOnly();

    #pragma warning disable CS8618 // Required by Entity Framework
    private Buyer() { }

    public Buyer(string identity) : this()
    {
        Guard.Against.NullOrEmpty(identity, nameof(identity));
        IdentityGuid = identity;
    }

    public PaymentMethod AddPendingPaymentMethod(string lastDigits, string expiry, string providerRequestId)
    {
        var method = new PaymentMethod(lastDigits, expiry, providerRequestId);
        _paymentMethods.Add(method);
        return method;
    }

    public void RemovePaymentMethod(PaymentMethod method) => _paymentMethods.Remove(method);

    public void SetProviderCustomerId(string? customerId)
    {
        if (!string.IsNullOrWhiteSpace(customerId) && string.IsNullOrWhiteSpace(ProviderCustomerId))
        {
            ProviderCustomerId = customerId;
        }
    }

    public PaymentMethod? FindActivePaymentMethod(int paymentMethodId) =>
        _paymentMethods.FirstOrDefault(m => m.Id == paymentMethodId && m.Status == PaymentMethodStatus.Active);
}
