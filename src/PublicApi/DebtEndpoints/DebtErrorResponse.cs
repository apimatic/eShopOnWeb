namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>Why the debt manager could not carry out a request.</summary>
public class DebtErrorResponse
{
    public int StatusCode { get; set; }
    public string Reason { get; set; } = string.Empty;
}
