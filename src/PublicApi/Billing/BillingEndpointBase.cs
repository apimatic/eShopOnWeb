using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Shared helpers for billing endpoints: resolve the JWT caller and translate billing failures
/// into a 4xx response with a reason.
/// </summary>
public abstract class BillingEndpoint<TRequest>
{
    protected abstract Task<IResult> HandleCoreAsync(TRequest request, ClaimsPrincipal user);

    protected async Task<IResult> ExecuteAsync(TRequest request, ClaimsPrincipal user)
    {
        try
        {
            return await HandleCoreAsync(request, user);
        }
        catch (MaxioBillingException exception)
        {
            return BillingResults.Error(exception.StatusCode, exception.Message);
        }
    }

    protected static string RequireUsername(ClaimsPrincipal user)
    {
        var name = user.Identity?.Name
            ?? user.FindFirst(ClaimTypes.Name)?.Value
            ?? user.FindFirst("unique_name")?.Value
            ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value;

        return string.IsNullOrWhiteSpace(name)
            ? throw new MaxioBillingException(401, "The access token does not identify a user.")
            : name!;
    }

    protected static DateOnly ParseDate(string? value, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new MaxioBillingException(400, $"{fieldName} is required (YYYY-MM-DD).");
        }

        if (!DateOnly.TryParseExact(
                value.Trim(),
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var date))
        {
            throw new MaxioBillingException(400, $"{fieldName} must use the YYYY-MM-DD format.");
        }

        return date;
    }
}
