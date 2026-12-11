using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

internal static class Auth
{
    /// <summary>The caller's user name, taken from the JWT name claim.</summary>
    public static string? UserName(ClaimsPrincipal user) => user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.Name);
}

public class PlanRequest
{
    public string? PlanHandle { get; set; }
}

public class CreatePlanRequest
{
    public string? Name { get; set; }
    public decimal? MonthlyPrice { get; set; }
    public string? Brand { get; set; }
}

public class CurrencyPriceRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}

public class NextBillingDateRequest
{
    public string? NextBillingDate { get; set; }
}
