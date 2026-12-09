using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Studio;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioEndpointHelper
{
    /// <summary>The caller, taken from the validated JWT; never from the request body.</summary>
    public static string UserName(ClaimsPrincipal user)
    {
        var name = user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name)) throw new StudioException(401, "Sign in to use the studio.");
        return name;
    }

    /// <summary>Runs one request's Mindbody work inside the request's time budget.</summary>
    public static async Task<IResult> RunAsync<T>(HttpContext http, MindbodyGateway gateway, Func<CancellationToken, Task<T>> work)
    {
        using var budget = gateway.StartBudget(http.RequestAborted);
        try
        {
            return Results.Ok(await work(budget.Token));
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio system did not answer in time.", true);
        }
    }

    public static bool Any(StudioClientDetails d) =>
        d.FirstName is not null || d.LastName is not null || d.HomeLocationId is not null || d.StreetAddress is not null ||
        d.City is not null || d.State is not null || d.PostalCode is not null || d.DateOfBirth is not null ||
        d.MobilePhone is not null || d.HowHeard is not null;
}
