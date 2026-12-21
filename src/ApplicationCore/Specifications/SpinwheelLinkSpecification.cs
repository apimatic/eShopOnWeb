using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities.DebtManagerAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

public sealed class SpinwheelLinkByBuyerSpecification : Specification<SpinwheelLink>
{
    public SpinwheelLinkByBuyerSpecification(string buyerId)
    {
        Query.Where(l => l.BuyerId == buyerId);
    }
}

public sealed class SpinwheelLinkBySpinwheelUserSpecification : Specification<SpinwheelLink>
{
    public SpinwheelLinkBySpinwheelUserSpecification(string spinwheelUserId)
    {
        Query.Where(l => l.SpinwheelUserId == spinwheelUserId);
    }
}
