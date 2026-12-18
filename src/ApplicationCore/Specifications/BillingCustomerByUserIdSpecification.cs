using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

public class BillingCustomerByUserIdSpecification : Specification<BillingCustomer>
{
    public BillingCustomerByUserIdSpecification(string userId)
    {
        Query.Where(customer => customer.UserId == userId);
    }
}
