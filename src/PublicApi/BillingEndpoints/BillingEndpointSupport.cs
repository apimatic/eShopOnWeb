using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public static class BillingEndpointSupport
{
    public const string ShopperScheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Administrators = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller's identity always comes from the JWT, never from the request.</summary>
    public static string? Shopper(ClaimsPrincipal user) => user.FindFirst(ClaimTypes.Name)?.Value;

    public static IResult Error(int status, string message) =>
        Results.Json(new ErrorDetails { StatusCode = status, Message = message }, statusCode: status);

    /// <summary>Runs a gateway operation as the signed-in shopper.</summary>
    public static async Task<IResult> RunAsync(ClaimsPrincipal user, Func<string, Task<IResult>> operation)
    {
        var shopper = Shopper(user);
        if (string.IsNullOrWhiteSpace(shopper)) return Error(StatusCodes.Status401Unauthorized, "The token does not identify a user.");
        return await RunAsync(() => operation(shopper));
    }

    /// <summary>What the app cannot carry out becomes a 4xx (or, for billing-system faults, 5xx) with a reason.</summary>
    public static async Task<IResult> RunAsync(Func<Task<IResult>> operation)
    {
        try
        {
            return await operation();
        }
        catch (MaxioException e)
        {
            return Error(e.StatusCode, e.Message);
        }
    }

    public static bool TryParseDate(string? text, out DateOnly date) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
}
