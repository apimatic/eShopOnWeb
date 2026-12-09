using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public class ClassListResponse
{
    public System.Collections.Generic.IReadOnlyList<ClassDto> Classes { get; set; } = [];
    /// <summary>False when the studio's list could not be read to its end.</summary>
    public bool IsComplete { get; set; }
}

public record ClassListRequest(string? From, string? To, CancellationToken Ct);

/// <summary>Lists the studio's classes a shopper can attend for a range of days.</summary>
public class ClassListEndpoint : IEndpoint<IResult, ClassListRequest, StudioQueryService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (string? from, string? to, StudioQueryService queries, CancellationToken ct) =>
            {
                return await HandleAsync(new ClassListRequest(from, to, ct), queries);
            })
            .Produces<ClassListResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(ClassListRequest request, StudioQueryService queries)
    {
        using var budget = StudioEndpointSupport.Budget(request.Ct);
        var (classes, complete) = await queries.ClassesAsync(request.From, request.To, budget.Token);
        return Results.Ok(new ClassListResponse { Classes = classes, IsComplete = complete });
    }
}
