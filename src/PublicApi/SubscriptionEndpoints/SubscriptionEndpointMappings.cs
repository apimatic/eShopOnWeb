using System.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maps the application-level subscription records to API DTOs, and billing failures to
/// ProblemDetails. A provider 4xx (the caller can act on it) keeps its status; everything else
/// — transport, credentials, provider 5xx, unknown outcomes — surfaces as 502. Provider error
/// detail that describes the caller's input may travel on the wire; SDK internals never do.
/// </summary>
internal static class SubscriptionEndpointMappings
{
    public static SubscriptionDto ToDto(SubscriptionInfo info) => new()
    {
        Id = info.Id,
        Reference = info.Reference,
        State = info.State,
        ProductPriceInCents = info.ProductPriceInCents,
        CurrentPeriodEndsAt = info.CurrentPeriodEndsAt,
        CreatedAt = info.CreatedAt,
        ProductHandle = info.ProductHandle,
        ProductName = info.ProductName,
    };

    public static SubscriptionPlanDto ToDto(SubscriptionPlanInfo plan) => new()
    {
        ProductId = plan.ProductId,
        Handle = plan.Handle,
        Name = plan.Name,
        Description = plan.Description,
        PricePoints = plan.PricePoints.Select(ToDto).ToList(),
    };

    public static SubscriptionPlanPricePointDto ToDto(SubscriptionPlanPricePointInfo pricePoint) => new()
    {
        Id = pricePoint.Id,
        Handle = pricePoint.Handle,
        Name = pricePoint.Name,
        PriceInCents = pricePoint.PriceInCents,
        Interval = pricePoint.Interval,
        IntervalUnit = pricePoint.IntervalUnit,
        Type = pricePoint.Type,
    };

    public static IResult ToProblem(string title, SubscriptionBillingException ex) =>
        Results.Problem(detail: ex.Message, statusCode: MapStatus(ex.ProviderStatusCode), title: title);

    public static IResult ToProblem(string title, SubscriptionEnrollmentResult result) =>
        Results.Problem(detail: result.Message, statusCode: MapStatus(result.ProviderStatusCode), title: title);

    private static int MapStatus(int? providerStatusCode) =>
        providerStatusCode is >= 400 and < 500 ? providerStatusCode.Value : StatusCodes.Status502BadGateway;
}