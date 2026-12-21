using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Saves the details sent for several debts, then reports which debts can now be paid
/// </summary>
public class MakeDebtsPayableEndpoint : IEndpoint
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/debts/payable",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (JsonElement body, System.Security.Claims.ClaimsPrincipal user, HttpContext http, DebtLinkStore store, SpinwheelDebtService debts) =>
            {
                return await DebtEndpointSupport.RunAsync(async ct =>
                {
                    // the body is the list of debts (a { "debts": [...] } wrapper is accepted too)
                    var items = Parse(body);
                    var userId = await DebtEndpointSupport.LinkedUserAsync(store, user);
                    return Results.Ok(await debts.MakePayableAsync(userId, items, ct));
                }, http, System.TimeSpan.FromSeconds(120), write: true);
            })
            .Produces<List<PayableResultDto>>()
            .WithTags("DebtEndpoints");
    }

    private static List<PayableDebtDto> Parse(JsonElement body)
    {
        try
        {
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("debts", out var inner))
                body = inner;
            if (body.ValueKind != JsonValueKind.Array)
                throw new DebtApiException(400, "Send a list of debts, each with a debtId and its details.");
            var items = body.Deserialize<List<PayableDebtDto>>(JsonOptions) ?? new();
            if (items.Count == 0 || items.Any(i => i is null))
                throw new DebtApiException(400, "Send at least one debt.");
            return items;
        }
        catch (JsonException)
        {
            throw new DebtApiException(400, "The list of debts could not be read.");
        }
    }
}
