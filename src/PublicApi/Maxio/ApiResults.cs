using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class ApiResults
{
    public static IResult Failure(BillingException exception) =>
        Results.Json(new { error = exception.Message }, statusCode: exception.StatusCode);
}
