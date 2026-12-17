namespace Microsoft.eShopWeb.PublicApi.ReconciliationEndpoints;

public class ReconciliationRequest : BaseRequest
{
    public string? From { get; set; }
    public string? To { get; set; }

    public ReconciliationRequest()
    {
    }

    public ReconciliationRequest(string? from, string? to)
    {
        From = from;
        To = to;
    }
}
