using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioResults
{
    /// <summary>The app cannot carry out the request: the status plus a reason, in the project's error shape.</summary>
    public static IResult Failure(StudioException ex) =>
        Results.Json(new { statusCode = ex.Status, code = ex.Code, message = ex.Message }, statusCode: ex.Status);
}
