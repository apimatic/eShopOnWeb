using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

public sealed class SpinwheelUserLinkByUserNameSpec : Specification<SpinwheelUserLink>
{
    public SpinwheelUserLinkByUserNameSpec(string eShopUserName)
    {
        Query.Where(l => l.EShopUserName == eShopUserName);
    }
}
