using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

internal static class DebtEndpointSupport
{
    public static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(30);

    public static IResult Error(int status, string message) =>
        Results.Json(new ErrorDetails { StatusCode = status, Message = message }, statusCode: status);

    /// <summary>The caller's identity comes from the JWT (<see cref="ClaimTypes.Name"/>).</summary>
    public static string? Shopper(ClaimsPrincipal user) => user.Identity?.Name;

    public static async Task<string> LinkedUserAsync(DebtLinkStore store, ClaimsPrincipal user)
    {
        var shopper = Shopper(user) ?? throw new DebtApiException(401, "The token does not identify a shopper.");
        return await store.GetLinkedUserIdAsync(shopper)
            ?? throw new DebtApiException(409, "No Spinwheel user is linked yet. Link one first with PUT /api/debts/link.");
    }

    /// <summary>
    /// Runs one endpoint body under a total budget. A read also stops when the caller hangs up; a
    /// write runs on its budget alone so a hang-up never cuts it after Spinwheel may have acted.
    /// </summary>
    public static async Task<IResult> RunAsync(Func<CancellationToken, Task<IResult>> body, HttpContext http, TimeSpan budget, bool write)
    {
        using var cts = write
            ? new CancellationTokenSource(budget)
            : CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        if (!write) cts.CancelAfter(budget);
        try
        {
            return await body(cts.Token);
        }
        catch (DebtApiException ex)
        {
            return Error(ex.Status, ex.Message);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            return Error(504, "The debt service did not answer in time.");
        }
    }
}
