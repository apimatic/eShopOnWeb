using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Studio;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioResults
{
    /// <summary>Runs a handler; when the app cannot carry out the request the answer is a 4xx (or 503) with a reason.</summary>
    public static async Task<IResult> RunAsync(Func<Task<IResult>> handler)
    {
        try
        {
            return await handler();
        }
        catch (StudioException ex)
        {
            return Error(ex.Status, ex.Message);
        }
    }

    public static IResult Error(int status, string message) =>
        Results.Json(new ErrorDetails { StatusCode = status, Message = message }, statusCode: status);

    /// <summary>The caller's identity comes from the JWT, never from the request.</summary>
    public static string CallerName(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new StudioException(401, "The token carries no user name.");

    /// <summary>A date ("2027-01-15") or a date-time; only the calendar day matters.</summary>
    public static DateOnly? ParseDay(string? text, string name)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (DateOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)) return DateOnly.FromDateTime(dt.DateTime);
        throw StudioException.BadRequest("'" + name + "' is not a date.");
    }
}
