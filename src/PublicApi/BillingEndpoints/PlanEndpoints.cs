using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

internal static class BillingEndpointHelpers
{
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity comes from the JWT (the token carries the user name, not an e-mail or id).</summary>
    public static string UserName(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name
        ?? throw new BillingException(401, "The token carries no user name.");

    /// <summary>Reads a string member of a JSON body, accepting aliases; absent/blank -> null. Two present values must agree.</summary>
    public static string? Text(JsonElement body, params string[] names)
    {
        string? found = null;
        foreach (var n in names)
        {
            if (!TryProp(body, n, out var v) || v.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;
            var s = v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString();
            if (string.IsNullOrWhiteSpace(s)) continue;
            if (found is not null && !string.Equals(found, s.Trim(), System.StringComparison.OrdinalIgnoreCase))
                throw BillingException.BadRequest($"'{names[0]}' and '{n}' disagree.");
            found = s.Trim();
        }
        return found;
    }

    public static bool TryProp(JsonElement body, string name, out JsonElement value)
    {
        value = default;
        if (body.ValueKind != JsonValueKind.Object) return false;
        foreach (var p in body.EnumerateObject())
        {
            if (string.Equals(p.Name, name, System.StringComparison.OrdinalIgnoreCase)) { value = p.Value; return true; }
        }
        return false;
    }
}

/// <summary>
/// Lists the plans a shopper can subscribe to
/// </summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingEndpointHelpers.Jwt)] async (PlanCatalog catalog, CancellationToken ct) =>
            {
                var result = await catalog.ListAsync(ct);
                return Results.Ok(new { plans = result.Plans, truncated = result.Truncated });
            })
            .WithTags("BillingEndpoints");
    }
}
