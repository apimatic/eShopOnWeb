using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class PlanListEndpoint : IEndpoint<IResult, NoRequest>
{
    private readonly MaxioApiService _api;
    private readonly IHttpContextAccessor _http;

    public PlanListEndpoint(MaxioApiService api, IHttpContextAccessor http)
    {
        _api = api;
        _http = http;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async () => await HandleAsync(new NoRequest()))
            .Produces<PlanListResponse>()
            .WithTags("PlanEndpoints");
    }

    public async Task<IResult> HandleAsync(NoRequest request)
    {
        try
        {
            var ct = _http.HttpContext?.RequestAborted ?? default;
            var plans = await _api.ListPlansAsync(ct);
            var response = new PlanListResponse
            {
                Plans = plans.Select(MaxioMapping.ToPlanDto).ToList()
            };

            return Results.Ok(response);
        }
        catch (Exception ex)
        {
            return MaxioResults.FromException(ex);
        }
    }
}
