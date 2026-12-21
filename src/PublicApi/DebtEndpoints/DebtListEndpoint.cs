using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class ListDebtsRequest : BaseRequest
{
    public ListDebtsRequest(string buyerId, CancellationToken cancellationToken)
    {
        BuyerId = buyerId;
        CancellationToken = cancellationToken;
    }

    public string BuyerId { get; }
    public CancellationToken CancellationToken { get; }
}

public class ListDebtsResponse : BaseResponse
{
    public ListDebtsResponse(Guid correlationId) : base(correlationId) { }
    public ListDebtsResponse() { }

    public List<DebtDto> Debts { get; set; } = new();
}

/// <summary>
/// Lists every debt Spinwheel holds for the shopper's linked Spinwheel user.
/// </summary>
public class DebtListEndpoint : IEndpoint<IResult, ListDebtsRequest, DebtService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/debts",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, DebtService debtService, CancellationToken cancellationToken) =>
                await DebtEndpointSupport.RunAsync(user, buyerId =>
                    HandleAsync(new ListDebtsRequest(buyerId, cancellationToken), debtService)))
            .Produces<ListDebtsResponse>()
            .Produces<DebtErrorResponse>(StatusCodes.Status409Conflict)
            .WithTags(DebtEndpointSupport.Tag);
    }

    public async Task<IResult> HandleAsync(ListDebtsRequest request, DebtService debtService)
    {
        var debts = await debtService.GetDebtsAsync(request.BuyerId, request.CancellationToken);
        var response = new ListDebtsResponse(request.CorrelationId());
        response.Debts.AddRange(debts);
        return Results.Ok(response);
    }
}
