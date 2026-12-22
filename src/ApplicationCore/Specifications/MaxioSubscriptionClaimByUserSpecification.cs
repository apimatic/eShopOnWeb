using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

public class MaxioSubscriptionClaimByUserSpecification : Specification<MaxioSubscriptionClaim>
{
    public MaxioSubscriptionClaimByUserSpecification(string userId)
    {
        Query.Where(claim => claim.UserId == userId);
    }
}