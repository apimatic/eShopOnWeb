using System.Linq;
using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

public class BillingClaimByKeySpecification : Specification<BillingClaim>, ISingleResultSpecification
{
    public BillingClaimByKeySpecification(string key)
    {
        Query.Where(c => c.Key == key).AsNoTracking();
    }
}
