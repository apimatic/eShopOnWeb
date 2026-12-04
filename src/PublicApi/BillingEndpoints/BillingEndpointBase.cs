using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public static class BillingResults
{
    /// <summary>Runs a billing handler; a refusal becomes a 4xx/5xx answer carrying the reason.</summary>
    public static async Task<IResult> RunAsync(Func<Task<IResult>> handler)
    {
        try
        {
            return await handler();
        }
        catch (BillingException e)
        {
            return Results.Json(new { statusCode = e.StatusCode, message = e.Message }, statusCode: e.StatusCode);
        }
    }
}

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

public record CreatePlanRequest(string? Name, decimal MonthlyPrice, int BrandId);

public record CurrencyPriceRequest(string? Currency, decimal Price);

public record NextBillingDateRequest(string? Date);
