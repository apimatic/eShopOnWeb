using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? Price, string? Brand);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

internal static class BillingEndpointSupport
{
    /// <summary>The caller's identity, from the JWT name claim.</summary>
    public static string? Caller(ClaimsPrincipal user)
    {
        var name = user.FindFirst(ClaimTypes.Name)?.Value?.Trim();
        return string.IsNullOrEmpty(name) ? null : name;
    }

    public static bool TryParseDate(string? text, out DateOnly date) =>
        DateOnly.TryParseExact(text?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    public static IResult Problem(int status, string message) =>
        Results.Json(new { statusCode = status, message }, statusCode: status);

    /// <summary>Runs a billing action; a failure becomes its HTTP status with a reason.</summary>
    public static async Task<IResult> ExecuteAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (BillingException ex)
        {
            return Problem(ex.StatusCode, ex.Message);
        }
    }

    /// <summary>Runs an action for the signed-in shopper.</summary>
    public static Task<IResult> AsShopperAsync(ClaimsPrincipal user, Func<string, Task<IResult>> action)
    {
        var caller = Caller(user);
        if (caller is null) return Task.FromResult(Problem(401, "The token carries no identity."));
        return ExecuteAsync(() => action(caller));
    }
}
