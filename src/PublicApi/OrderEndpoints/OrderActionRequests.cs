namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class FulfilOrderRequest
{
    public int OrderId { get; set; }
}

public class CancelOrderRequest
{
    public int OrderId { get; set; }
}
