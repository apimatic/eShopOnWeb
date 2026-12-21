using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Spinwheel;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Turns a debt request the app cannot carry out into a 4xx answer with a reason. One place, so every debt endpoint
/// answers the same failure the same way.
/// </summary>
public static class DebtEndpointResults
{
    public const string Tag = "DebtEndpoints";

    public static async Task<IResult> RunAsync(Func<Task<IResult>> handler)
    {
        try
        {
            return await handler();
        }
        catch (DebtManagerException ex)
        {
            return Error(ex.StatusCode, ex.Reason);
        }
        catch (SpinwheelCallException ex)
        {
            return Error(ex.ClientStatus, ex.Reason);
        }
    }

    public static IResult Error(int statusCode, string reason) =>
        Results.Json(new DebtErrorResponse(statusCode, reason), statusCode: statusCode);
}
