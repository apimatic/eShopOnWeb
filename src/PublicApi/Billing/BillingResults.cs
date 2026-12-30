using System;
using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingResults
{
    /// <summary>Runs a billing handler and turns a <see cref="BillingException"/> into a status + reason.</summary>
    public static async Task<IResult> RunAsync(Func<Task<IResult>> handler)
    {
        try
        {
            return await handler();
        }
        catch (BillingException ex)
        {
            return Fail(ex.Status, ex.Message);
        }
    }

    public static IResult Fail(int status, string message) =>
        Results.Json(new ErrorDetails { StatusCode = status, Message = message }, statusCode: status);

    /// <summary>The caller's identity from the JWT (name claim); 401 when absent.</summary>
    public static string Identity(ClaimsPrincipal user)
    {
        var id = user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(id))
            throw new BillingException(401, "The token carries no user identity.");
        return id;
    }

    public static int ParseId(string? raw, string what)
    {
        if (!int.TryParse(raw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) || id <= 0)
            throw new BillingException(400, $"'{raw}' is not a valid {what} id.");
        return id;
    }
}
