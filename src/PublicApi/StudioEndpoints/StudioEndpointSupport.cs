using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Studio;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Shared by the studio endpoints: the total time budget and the one mapping from failures to a 4xx/5xx with a reason.</summary>
public static class StudioEndpointSupport
{
    /// <summary>End to end budget for a shopper request (the mobile app resends after its own timeout).</summary>
    public static readonly TimeSpan ShopperBudget = TimeSpan.FromSeconds(25);
    public static readonly TimeSpan AdminBudget = TimeSpan.FromSeconds(40);

    public static string? BuyerOf(ClaimsPrincipal user) => user.Identity?.Name;

    public static IResult Error(int status, string reason)
        => Results.Json(new ErrorDetails { StatusCode = status, Message = reason }, statusCode: status);

    public static async Task<IResult> RunAsync(CancellationToken requestAborted, TimeSpan budget, Func<CancellationToken, Task<object>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(budget);
        try
        {
            return Results.Ok(await work(cts.Token));
        }
        catch (StudioException ex)
        {
            return Error(ex.StatusCode, ex.Message);
        }
        catch (MindbodyRefusal ex)
        {
            var mapped = ex.ToStudioException();
            return Error(mapped.StatusCode, mapped.Message);
        }
        catch (MindbodyUnknownException)
        {
            return Error(504, "The studio system did not answer; send the request again.");
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            return Error(504, "The studio system did not answer in time; send the request again.");
        }
    }
}
