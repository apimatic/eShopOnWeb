using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Lists the studio classes a shopper can attend, for a range of days (default: today and the next 7 days)
/// </summary>
public class ClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, HttpContext http, StudioService studio) =>
            {
                var result = await studio.ListClassesAsync(
                    http.User.Identity?.Name,
                    StudioEndpointHelpers.ParseDate(from, "from"),
                    StudioEndpointHelpers.ParseDate(to, "to"));
                return Results.Ok(result);
            })
            .WithTags("StudioEndpoints");
    }
}
