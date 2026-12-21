using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities.DebtManagerAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

public sealed class SpinwheelLinkByBuyerSpecification : Specification<SpinwheelLink>, ISingleResultSpecification<SpinwheelLink>
{
    public SpinwheelLinkByBuyerSpecification(string buyerId)
    {
        Query.Where(link => link.BuyerId == buyerId);
    }
}

public sealed class SpinwheelLinkByUserIdSpecification : Specification<SpinwheelLink>, ISingleResultSpecification<SpinwheelLink>
{
    public SpinwheelLinkByUserIdSpecification(string spinwheelUserId)
    {
        Query.Where(link => link.SpinwheelUserId == spinwheelUserId);
    }
}
