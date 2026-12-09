using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Shared plumbing of the studio endpoints: the whole-request time budget.</summary>
public static class StudioEndpoint
{
    public static async Task<IResult> RunAsync(HttpContext http, MindbodyGateway mb, bool write, Func<CancellationToken, Task<IResult>> work)
    {
        using var budget = mb.NewBudget(http.RequestAborted, write);
        try
        {
            return await work(budget.Token);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !http.RequestAborted.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio did not answer in time.", "StudioUnavailable");
        }
    }
}
