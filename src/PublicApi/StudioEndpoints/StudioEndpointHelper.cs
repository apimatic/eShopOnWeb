using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Studio;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioEndpointHelper
{
    /// <summary>Total time one studio request may take: the app's clients resend after silence, so answer before that.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    public static string? Caller(ClaimsPrincipal user) => user.Identity?.Name;

    public static IResult Error(int status, string code, string message)
        => Results.Json(new { statusCode = status, code, message }, statusCode: status);

    public static async Task<IResult> RunAsync(CancellationToken requestAborted, Func<CancellationToken, Task<IResult>> action)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await action(cts.Token);
        }
        catch (StudioException ex)
        {
            return Error(ex.StatusCode, ex.Code, ex.Message);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            return Error(503, "timeout", "The studio system did not answer in time; repeat the request.");
        }
    }
}
