using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public static class SubscriptionClaimStates
{
    public const string Pending = "Pending";
    public const string Completed = "Completed";
    public const string Unknown = "Unknown";
}

public static class SubscriptionClaimKinds
{
    public const string Customer = "customer";
    public const string Subscription = "subscription";
}

public sealed record ClaimAttempt(bool Acquired, SubscriptionClaim? Existing);

public interface ISubscriptionClaimStore
{
    Task<ClaimAttempt> TryClaimAsync(
        string claimKey,
        string userId,
        string kind,
        string reference,
        string? productHandle,
        CancellationToken cancellationToken);

    Task<SubscriptionClaim?> GetAsync(string claimKey, CancellationToken cancellationToken);

    Task CompleteAsync(
        string claimKey,
        int? maxioCustomerId,
        int? maxioSubscriptionId,
        CancellationToken cancellationToken);

    Task MarkUnknownAsync(string claimKey, CancellationToken cancellationToken);

    Task ReleaseAsync(string claimKey, CancellationToken cancellationToken);
}
