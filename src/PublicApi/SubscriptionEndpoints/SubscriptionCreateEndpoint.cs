using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Options;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan.
///
/// Idempotent by design: the Maxio customer is keyed by a deterministic reference derived
/// from the caller's identity, and the subscription is keyed by a deterministic reference
/// derived from the caller + plan. Re-subscribing (e.g. a double-clicked button) returns the
/// existing subscription instead of creating duplicates; concurrent duplicates lose the
/// reference-uniqueness race at Maxio and are reconciled by re-reading the existing record.
/// If the user's previous subscription to the plan has ended (canceled/expired), a new
/// subscription is created with a "-r{n}" reference suffix instead of resurrecting the
/// dead one.
///
/// Subscriptions are created with payment collection method "remittance": this flow does not
/// capture payment details, and Maxio rejects card-less subscriptions billed "automatic"
/// ("No payment method was on file"). With remittance, Maxio invoices the customer for each
/// period instead of charging a stored card.
/// </summary>
public class SubscriptionCreateEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, IMaxioClient>
{
    /// <summary>Maxio payment collection method used for card-less signups (see class remarks).</summary>
    private const string PaymentCollectionMethodRemittance = "remittance";

    private readonly IOptions<MaxioOptions> _maxioOptions;

    public SubscriptionCreateEndpoint(IOptions<MaxioOptions> maxioOptions)
    {
        _maxioOptions = maxioOptions;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest request, IMaxioClient maxioClient, ClaimsPrincipal user) =>
            {
                return await HandleAsync(request, maxioClient, user);
            })
           .Produces<CreateSubscriptionResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    /// <summary>
    /// Interface implementation without caller identity; the route always supplies the
    /// authenticated principal, so this overload is never exercised by the HTTP pipeline.
    /// </summary>
    public Task<IResult> HandleAsync(CreateSubscriptionRequest request, IMaxioClient maxioClient)
    {
        return Task.FromResult(Results.Unauthorized());
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, IMaxioClient maxioClient, ClaimsPrincipal user)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle) && request.PlanId is null)
        {
            return Results.BadRequest(new ErrorDetails
            {
                StatusCode = StatusCodes.Status400BadRequest,
                Message = "Either 'planHandle' or 'planId' must be provided."
            });
        }

        var userKey = SubscriptionUserIdentity.GetUserKey(user);
        if (string.IsNullOrWhiteSpace(userKey))
        {
            return Results.Unauthorized();
        }

        var response = new CreateSubscriptionResponse(request.CorrelationId());

        // 1. Resolve the plan within the configured product family.
        var plan = await ResolvePlanAsync(maxioClient, request);
        if (plan is null)
        {
            var identifier = request.PlanId is not null ? $"id '{request.PlanId}'" : $"'{request.PlanHandle}'";
            return Results.NotFound(new ErrorDetails
            {
                StatusCode = StatusCodes.Status404NotFound,
                Message = $"Subscription plan {identifier} was not found in the configured Maxio product family."
            });
        }

        // 2. Get-or-create the Maxio customer for this eShopOnWeb user.
        var customerReference = SubscriptionUserIdentity.GetCustomerReference(userKey);
        var customer = await maxioClient.GetCustomerByReferenceAsync(customerReference);
        if (customer is null)
        {
            try
            {
                customer = await maxioClient.CreateCustomerAsync(new MaxioCreateCustomerRequest
                {
                    Email = userKey,
                    FirstName = SubscriptionUserIdentity.GetFirstName(userKey),
                    LastName = SubscriptionUserIdentity.GetLastName(userKey),
                    Reference = customerReference
                });
            }
            catch (MaxioApiException ex) when (ex.IsDuplicateReference)
            {
                // Lost a race with a concurrent request: the customer now exists.
                customer = await maxioClient.GetCustomerByReferenceAsync(customerReference)
                    ?? throw ex;
            }
        }

        // 3. Reuse the existing subscription when this user already has a live one for this
        //    plan. Subscriptions that have ended (canceled/expired) are not reused: Maxio
        //    cannot reactivate them, so a fresh subscription is created instead.
        var baseSubscriptionReference = SubscriptionUserIdentity.GetSubscriptionReference(userKey, plan.Handle ?? plan.Id.ToString());
        var relatedSubscriptions = (await maxioClient.ListCustomerSubscriptionsAsync(customer.Id))
            .Where(s => MatchesSubscriptionReference(s.Reference, baseSubscriptionReference))
            .ToList();

        var liveSubscription = relatedSubscriptions
            .Where(s => !IsTerminatedState(s.State))
            .OrderByDescending(s => s.CreatedAt)
            .FirstOrDefault();

        if (liveSubscription is not null)
        {
            response.Subscription = MaxioSubscriptionMapper.MapSubscription(liveSubscription);
            response.Created = false;
            return Results.Ok(response);
        }

        // 4. Otherwise create it. The base reference may already be taken by an ended
        //    subscription, in which case a "-r{n}" suffix keeps the reference unique while
        //    staying deterministic (derived from the existing records, so concurrent
        //    re-subscribes compute the same reference and the 422 race is reconciled below).
        var subscriptionReference = ResolveNewSubscriptionReference(baseSubscriptionReference, relatedSubscriptions);
        MaxioSubscription subscription;
        try
        {
            subscription = await maxioClient.CreateSubscriptionAsync(new MaxioCreateSubscriptionRequest
            {
                CustomerId = customer.Id,
                ProductHandle = plan.Handle,
                PaymentCollectionMethod = PaymentCollectionMethodRemittance,
                Reference = subscriptionReference
            });
        }
        catch (MaxioApiException ex) when (ex.IsDuplicateReference)
        {
            // Lost a race with a concurrent request: the subscription now exists.
            subscription = await maxioClient.FindSubscriptionByReferenceAsync(subscriptionReference)
                ?? throw ex;

            response.Subscription = MaxioSubscriptionMapper.MapSubscription(subscription);
            response.Created = false;
            return Results.Ok(response);
        }

        response.Subscription = MaxioSubscriptionMapper.MapSubscription(subscription);
        response.Created = true;
        return Results.Created($"api/subscriptions/{subscription.Id}", response);
    }

    private async Task<MaxioProduct?> ResolvePlanAsync(IMaxioClient maxioClient, CreateSubscriptionRequest request)
    {
        var familyHandle = _maxioOptions.Value.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(familyHandle))
        {
            throw new MaxioNotConfiguredException(
                $"Maxio configuration is incomplete: '{MaxioOptions.SectionName}:ProductFamilyHandle' is not set.");
        }

        var productFamily = await maxioClient.FindProductFamilyByHandleAsync(familyHandle);
        if (productFamily is null)
        {
            throw new MaxioConfigurationException(
                $"Product family '{familyHandle}' was not found on the configured Maxio site.");
        }

        var products = await maxioClient.ListProductsAsync(productFamily.Id);

        return products.FirstOrDefault(p =>
            p.ArchivedAt is null &&
            !string.IsNullOrWhiteSpace(p.IntervalUnit) &&
            ((request.PlanId is not null && p.Id == request.PlanId.Value) ||
             (!string.IsNullOrWhiteSpace(request.PlanHandle) &&
              string.Equals(p.Handle, request.PlanHandle, StringComparison.OrdinalIgnoreCase))));
    }

    /// <summary>
    /// True when a subscription reference belongs to this user+plan slot: the base reference
    /// itself or one of its "-r{n}" re-subscription successors.
    /// </summary>
    private static bool MatchesSubscriptionReference(string? reference, string baseReference)
        => string.Equals(reference, baseReference, StringComparison.Ordinal)
           || (reference?.StartsWith(baseReference + "-r", StringComparison.Ordinal) == true);

    /// <summary>
    /// True for Maxio subscription states from which a subscription cannot resume
    /// (a new subscription is required instead).
    /// </summary>
    private static bool IsTerminatedState(string? state)
        => string.Equals(state, "canceled", StringComparison.OrdinalIgnoreCase)
           || string.Equals(state, "expired", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Picks the unique Maxio reference for a new subscription: the base reference when it
    /// has never been used, otherwise "{base}-r{n}" with n one higher than the highest
    /// existing suffix. Deterministic given the current records, which keeps concurrent
    /// re-subscribes idempotent.
    /// </summary>
    private static string ResolveNewSubscriptionReference(string baseReference, IReadOnlyList<MaxioSubscription> relatedSubscriptions)
    {
        if (relatedSubscriptions.Count == 0)
        {
            return baseReference;
        }

        var suffixPrefix = baseReference + "-r";
        var highest = relatedSubscriptions
            .Select(s => s.Reference)
            .Where(r => r is not null && r.StartsWith(suffixPrefix, StringComparison.Ordinal))
            .Select(r => int.TryParse(r![(suffixPrefix.Length)..], out var n) ? n : 0)
            .DefaultIfEmpty(1)
            .Max();

        return $"{suffixPrefix}{highest + 1}";
    }
}

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to (e.g. "eshop-pro").</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Numeric Maxio id of the plan to subscribe to. Alternative to <see cref="PlanHandle"/>.</summary>
    public long? PlanId { get; set; }
}

public class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public CreateSubscriptionResponse()
    {
    }

    public SubscriptionDto? Subscription { get; set; }

    /// <summary>True when a new subscription was created; false when an existing one was returned (idempotent re-subscribe).</summary>
    public bool Created { get; set; }
}