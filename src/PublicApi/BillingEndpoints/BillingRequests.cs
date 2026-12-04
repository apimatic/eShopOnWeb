using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;
public class SubscribeRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
    /// <summary>Alias of PlanHandle.</summary>
    public string? ProductHandle { get; set; }
}

public class SwitchPlanRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
    /// <summary>Alias of PlanHandle.</summary>
    public string? ProductHandle { get; set; }
}

public class CreatePlanRequest : BaseRequest
{
    public string? Name { get; set; }
    public decimal? MonthlyPrice { get; set; }
    /// <summary>Alias of MonthlyPrice.</summary>
    public decimal? Price { get; set; }
    /// <summary>Id of a catalog brand.</summary>
    public int? BrandId { get; set; }
    /// <summary>Name of a catalog brand (used when BrandId is not given).</summary>
    public string? Brand { get; set; }
}

public class CurrencyPriceRequest : BaseRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}

public class NextBillingDateRequest : BaseRequest
{
    /// <summary>yyyy-MM-dd</summary>
    public string? Date { get; set; }
}

public static class BillingEndpointExtensions
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    public static string UserName(this ClaimsPrincipal principal) =>
        principal.Identity?.Name ?? throw new NotFoundException("Signed-in user not found.");
}
