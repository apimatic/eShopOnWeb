using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

public class SavedPaymentMethodsByShopperSpec : Specification<SavedPaymentMethod>
{
    public SavedPaymentMethodsByShopperSpec(string shopperId)
    {
        Query.Where(method => method.ShopperId == shopperId);
    }
}

public class SavedPaymentMethodByIdAndShopperSpec : Specification<SavedPaymentMethod>
{
    public SavedPaymentMethodByIdAndShopperSpec(int id, string shopperId)
    {
        Query.Where(method => method.Id == id && method.ShopperId == shopperId);
    }
}
