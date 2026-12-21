namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints.Spinwheel;

/// <summary>
/// The outcome of trying to save one debt's account details.
/// </summary>
internal class SaveResult
{
    public bool Saved { get; private init; }
    public string? Reason { get; private init; }

    /// <summary>The HTTP status feature 2 should answer with when <see cref="Saved"/> is false.</summary>
    public int FailureStatus { get; private init; }

    public static SaveResult Ok() => new() { Saved = true };

    public static SaveResult Fail(string reason, int failureStatus) =>
        new() { Saved = false, Reason = reason, FailureStatus = failureStatus };
}
