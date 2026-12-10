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
    /// The customer id PayPal generated for this buyer when their first card was vaulted; sent with later
    /// vault calls so all of the buyer's saved cards sit under one PayPal customer.
    /// </summary>
    public string? PayPalCustomerId { get; private set; }

    private List<PaymentMethod> _paymentMethods = new List<PaymentMethod>();

    public IEnumerable<PaymentMethod> PaymentMethods => _paymentMethods.AsReadOnly();

    /// <summary>Saved cards the buyer can see and pay with.</summary>
    public IEnumerable<PaymentMethod> ActivePaymentMethods => _paymentMethods.Where(p => p.Status == PaymentMethodStatus.Active);

    #pragma warning disable CS8618 // Required by Entity Framework
    private Buyer() { }

    public Buyer(string identity) : this()
    {
        Guard.Against.NullOrEmpty(identity, nameof(identity));
        IdentityGuid = identity;
    }

    /// <summary>The reference this app gives PayPal for the buyer — an opaque id, never the user name or e-mail.</summary>
    /// <summary>
    /// Random, stable reference for this buyer in PayPal calls: unlike the database id it never repeats across
    /// databases or installations sharing a PayPal account (PayPal-Request-Ids and the vault customer reference
    /// are derived from it).
    /// </summary>
    public string ExternalReference { get; private set; } = Guid.NewGuid().ToString("N");

    public string MerchantCustomerReference => $"eshop-{ExternalReference}";

    public void AssignPayPalCustomerId(string? payPalCustomerId)
    {
        if (PayPalCustomerId is null && !string.IsNullOrWhiteSpace(payPalCustomerId))
        {
            PayPalCustomerId = payPalCustomerId;
        }
    }

    public PaymentMethod AddCard(string vaultId, string? brand, string? last4, string? expiry, string? alias, DateTimeOffset now)
    {
        var method = new PaymentMethod(vaultId, brand, last4, expiry, alias, now);
        _paymentMethods.Add(method);
        return method;
    }

    public PaymentMethod? FindActive(int paymentMethodId) =>
        _paymentMethods.FirstOrDefault(p => p.Id == paymentMethodId && p.Status == PaymentMethodStatus.Active);

    public PaymentMethod? Find(int paymentMethodId) =>
        _paymentMethods.FirstOrDefault(p => p.Id == paymentMethodId);
}
