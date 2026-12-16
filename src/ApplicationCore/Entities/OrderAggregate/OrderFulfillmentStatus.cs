namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public enum OrderFulfillmentStatus
{
    AwaitingPayment,
    Authorized,
    Fulfilled,
    Cancelled
}
