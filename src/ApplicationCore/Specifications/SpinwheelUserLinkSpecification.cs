using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities.DebtManagerAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

public sealed class SpinwheelUserLinkByBuyerSpecification : Specification<SpinwheelUserLink>, ISingleResultSpecification<SpinwheelUserLink>
{
    public SpinwheelUserLinkByBuyerSpecification(string buyerId)
    {
        Query.Where(link => link.BuyerId == buyerId);
    }
}

public sealed class SpinwheelUserLinkBySpinwheelUserSpecification : Specification<SpinwheelUserLink>, ISingleResultSpecification<SpinwheelUserLink>
{
    public SpinwheelUserLinkBySpinwheelUserSpecification(string spinwheelUserId)
    {
        Query.Where(link => link.SpinwheelUserId == spinwheelUserId);
    }
}
