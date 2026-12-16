using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class MyOrdersResponse : BaseResponse
{
    public List<OrderView> Orders { get; set; } = new();
}

public class ListPaymentMethodsResponse : BaseResponse
{
    public List<SavedCardView> PaymentMethods { get; set; } = new();
}

public class DeletePaymentMethodResponse : BaseResponse
{
    public int PaymentMethodId { get; set; }
    public bool Deleted { get; set; }
}
