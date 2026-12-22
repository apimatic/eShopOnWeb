namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio.Models;

/// <summary>
/// The eShopOnWeb user a Maxio operation applies to. The Maxio customer "reference" is
/// derived from <see cref="UserId"/>, which makes customer creation idempotent across runs.
/// </summary>
/// <param name="UserId">The eShopOnWeb identity user id.</param>
/// <param name="Email">The user's email address (used for the Maxio customer record).</param>
public sealed record MaxioSubscriber(string UserId, string Email);

/// <summary>
/// Outcome of a subscribe operation. <see cref="Created"/> is false when an ongoing
/// subscription to the same plan already existed (idempotent replay).
/// </summary>
/// <param name="Subscription">The Maxio subscription.</param>
/// <param name="Created">True when a new subscription was created; false when an existing one was returned.</param>
public sealed record MaxioSubscribeResult(MaxioSubscription Subscription, bool Created);