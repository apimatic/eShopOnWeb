using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;
using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public class ListClassesRequest : BaseRequest
{
    public string? Buyer { get; init; }
    public string? From { get; init; }
    public string? To { get; init; }
    public CancellationToken Ct { get; init; }
}

/// <summary>Lists the classes a shopper can attend for a range of days (default: today and the next 7 days).</summary>
public class ListClassesEndpoint : IEndpoint<IResult, ListClassesRequest, StudioCatalogService, StudioClientService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, string? from, string? to, CancellationToken ct, StudioCatalogService catalog, StudioClientService clients) =>
            {
                return await HandleAsync(new ListClassesRequest { Buyer = StudioEndpointSupport.BuyerOf(user), From = from, To = to, Ct = ct }, catalog, clients);
            })
            .Produces<StudioClassListDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(ListClassesRequest request, StudioCatalogService catalog, StudioClientService clients)
    {
        if (!DateParsing.TryParse(request.From, out var from)) return StudioEndpointSupport.Error(400, "'from' must be a date like 2026-12-31.");
        if (!DateParsing.TryParse(request.To, out var to)) return StudioEndpointSupport.Error(400, "'to' must be a date like 2026-12-31.");
        return await StudioEndpointSupport.RunAsync(request.Ct, StudioEndpointSupport.ShopperBudget, async ct =>
        {
            var clientId = request.Buyer is null ? null : await clients.FindRegisteredAsync(request.Buyer, ct);
            return await catalog.ListClassesAsync(from, to, clientId, ct);
        });
    }
}

public class ListSlotsRequest : BaseRequest
{
    public int? SessionTypeId { get; init; }
    public string? From { get; init; }
    public string? To { get; init; }
    public CancellationToken Ct { get; init; }
}

/// <summary>Lists the times a session of a type can start on each day between two dates, whether or not a trainer is free.</summary>
public class ListSlotsEndpoint : IEndpoint<IResult, ListSlotsRequest, StudioCatalogService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? sessionTypeId, string? from, string? to, CancellationToken ct, StudioCatalogService catalog) =>
            {
                return await HandleAsync(new ListSlotsRequest { SessionTypeId = sessionTypeId, From = from, To = to, Ct = ct }, catalog);
            })
            .Produces<StudioSlotListDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(ListSlotsRequest request, StudioCatalogService catalog)
    {
        if (request.SessionTypeId is null) return StudioEndpointSupport.Error(400, "'sessionTypeId' is required.");
        if (!DateParsing.TryParse(request.From, out var from) || from is null) return StudioEndpointSupport.Error(400, "'from' is required, as a date like 2026-12-31.");
        if (!DateParsing.TryParse(request.To, out var to) || to is null) return StudioEndpointSupport.Error(400, "'to' is required, as a date like 2026-12-31.");
        return await StudioEndpointSupport.RunAsync(request.Ct, StudioEndpointSupport.ShopperBudget,
            async ct => await catalog.ListSlotsAsync(request.SessionTypeId.Value, from.Value, to.Value, ct));
    }
}

public class ListTrainersRequest : BaseRequest
{
    public CancellationToken Ct { get; init; }
}

/// <summary>Front-desk operators see every trainer with all their contact details.</summary>
public class ListTrainersEndpoint : IEndpoint<IResult, ListTrainersRequest, StudioCatalogService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CancellationToken ct, StudioCatalogService catalog) =>
            {
                return await HandleAsync(new ListTrainersRequest { Ct = ct }, catalog);
            })
            .Produces<StudioTrainerListDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(ListTrainersRequest request, StudioCatalogService catalog)
        => await StudioEndpointSupport.RunAsync(request.Ct, StudioEndpointSupport.AdminBudget, async ct => await catalog.ListTrainersAsync(ct));
}

internal static class DateParsing
{
    /// <summary>An absent value is fine (null); a present one must be yyyy-MM-dd.</summary>
    public static bool TryParse(string? text, out DateOnly? date)
    {
        date = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            date = d;
            return true;
        }
        return false;
    }
}
