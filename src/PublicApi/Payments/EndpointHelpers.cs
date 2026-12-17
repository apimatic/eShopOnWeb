using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class EndpointHelpers
{
    public static string GetBuyerId(HttpContext context)
    {
        var identity = context.User?.Identity;
        if (identity?.IsAuthenticated != true)
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "Authentication is required.");
        }

        var name = identity.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            name = context.User?.FindFirst(ClaimTypes.Name)?.Value
                ?? context.User?.FindFirst("unique_name")?.Value
                ?? context.User?.FindFirst("sub")?.Value;
        }
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "The authenticated caller has no name claim.");
        }
        return name;
    }

    public static bool IsAdmin(HttpContext context)
    {
        var adminRole = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
        if (context.User?.IsInRole(adminRole) == true)
        {
            return true;
        }
        return context.User?.Claims.Any(c =>
            (c.Type == ClaimTypes.Role || c.Type == "role" || c.Type == "roles")
            && string.Equals(c.Value, adminRole, StringComparison.OrdinalIgnoreCase)) == true;
    }
}

public static class EndpointResults
{
    public static async Task<IResult> ExecuteAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (PaymentOperationException ex)
        {
            return Results.Json(new
            {
                error = ex.Code,
                message = ex.Message
            }, statusCode: ex.StatusCode);
        }
        catch (PayPalApiException ex)
        {
            var status = ex.StatusCode is 400 or 422 ? 422 : 502;
            return Results.Json(new
            {
                error = string.IsNullOrWhiteSpace(ex.ErrorName) ? "PAYPAL_ERROR" : ex.ErrorName,
                message = ex.Message,
                issues = ex.Issues,
                paypalDebugId = ex.DebugId
            }, statusCode: status);
        }
        catch (InvalidOperationException ex)
        {
            return Results.Json(new
            {
                error = "CONFIGURATION_ERROR",
                message = ex.Message
            }, statusCode: 500);
        }
    }
}
