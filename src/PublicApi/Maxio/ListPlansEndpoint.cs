using System.Linq;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Lists the Maxio plans a shopper can subscribe to.
/// </summary>
public class ListPlansEndpoint : IEndpoint<IResult>
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public ListPlansEndpoint(MaxioAdvancedBillingClient client, IHttpContextAccessor httpContextAccessor)
    {
        _client = client;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans", async () => await HandleAsync())
            .Produces<PlansResponse>()
            .WithTags("Plans");
    }

    public async Task<IResult> HandleAsync()
    {
        try
        {
            var cancellationToken = MaxioHelpers.GetCancellationToken(_httpContextAccessor.HttpContext);
            var (plans, truncated) = await MaxioHelpers.ListPlansAsync(_client, cancellationToken);

            return Results.Ok(new PlansResponse
            {
                Plans = plans.Select(MaxioHelpers.MapPlan).ToList(),
                Truncated = truncated
            });
        }
        catch (MaxioProviderException exception)
        {
            return MaxioResults.FromException(exception);
        }
    }
}
