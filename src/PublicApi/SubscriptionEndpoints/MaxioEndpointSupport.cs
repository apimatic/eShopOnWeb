using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand);
public record CurrencyPriceRequest(string? Currency, double? Price);
public record NextBillingDateRequest(DateOnly? Date);

public static class MaxioEndpointSupport
{
    /// <summary>The caller's identity comes from the JWT (ClaimTypes.Name), never from the request.</summary>
    public static string? Caller(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name;

    /// <summary>Answers a request the app cannot carry out with a 4xx/5xx status and a reason.</summary>
    public static async Task<IResult> Answer(Func<Task<IResult>> body)
    {
        try { return await body(); }
        catch (MaxioException ex) { return Results.Json(new { error = ex.Reason }, statusCode: ex.Status); }
    }

    public static IResult Unauthenticated() => Results.Json(new { error = "The token carries no user name." }, statusCode: 401);
}
