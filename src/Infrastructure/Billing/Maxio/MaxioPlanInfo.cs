namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// A subscription plan offered to eShopOnWeb shoppers, projected from a Maxio
/// product that belongs to the configured product family.
/// </summary>
/// <param name="Id">The Maxio product id (informational; numeric ids are not stable across re-seeds).</param>
/// <param name="Handle">The stable Maxio product handle used to subscribe.</param>
/// <param name="Name">The plan name.</param>
/// <param name="Description">The plan description, if any.</param>
/// <param name="PriceInCents">The recurring price in integer cents.</param>
/// <param name="Interval">The numerical renewal interval.</param>
/// <param name="IntervalUnit">The renewal interval unit (month or day).</param>
/// <param name="InitialChargeInCents">The setup fee in integer cents, if any.</param>
/// <param name="TrialPriceInCents">The trial price in integer cents, if any.</param>
/// <param name="TrialInterval">The trial length, if any.</param>
/// <param name="TrialIntervalUnit">The trial interval unit, if any.</param>
/// <param name="Taxable">Whether the plan is taxable.</param>
public record MaxioPlanInfo(
    long Id,
    string Handle,
    string Name,
    string? Description,
    int PriceInCents,
    int Interval,
    string? IntervalUnit,
    int? InitialChargeInCents,
    int? TrialPriceInCents,
    int? TrialInterval,
    string? TrialIntervalUnit,
    bool Taxable);