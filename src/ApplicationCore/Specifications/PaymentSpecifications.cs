using System.Linq;
using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

public class OrderPaymentByOrderIdSpec : Specification<OrderPayment>, ISingleResultSpecification<OrderPayment>
{
    public OrderPaymentByOrderIdSpec(int orderId)
    {
        Query.Where(p => p.OrderId == orderId).Include(p => p.Refunds);
    }
}

public class OrderPaymentsByOrderIdsSpec : Specification<OrderPayment>
{
    public OrderPaymentsByOrderIdsSpec(int[] orderIds)
    {
        Query.Where(p => orderIds.Contains(p.OrderId)).Include(p => p.Refunds);
    }
}

/// <summary>Every payment that reached the provider (has a provider order), with its refunds.</summary>
public class OrderPaymentsWithProviderActivitySpec : Specification<OrderPayment>
{
    public OrderPaymentsWithProviderActivitySpec()
    {
        Query.Where(p => p.ProviderOrderId != null || p.AuthorizationId != null).Include(p => p.Refunds);
    }
}

public class BuyerWithPaymentMethodsSpec : Specification<Buyer>, ISingleResultSpecification<Buyer>
{
    public BuyerWithPaymentMethodsSpec(string identity)
    {
        Query.Where(b => b.IdentityGuid == identity).Include(b => b.PaymentMethods);
    }
}
