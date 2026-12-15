using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingResults
{
    public static IResult Error(int statusCode, string message) =>
        Results.Json(new BillingErrorResponse { StatusCode = statusCode, Message = message }, statusCode: statusCode);
}
