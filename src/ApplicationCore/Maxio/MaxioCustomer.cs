namespace Microsoft.eShopWeb.ApplicationCore.Maxio;

/// <summary>
/// A customer record in Maxio.
/// </summary>
public sealed record MaxioCustomer
{
    public required long Id { get; init; }

    /// <summary>
    /// Unique reference from the originating application (the eShopOnWeb user identifier).
    /// </summary>
    public required string Reference { get; init; }

    public required string FirstName { get; init; }

    public required string LastName { get; init; }

    public required string Email { get; init; }
}

/// <summary>
/// Identity information used to ensure a Maxio customer exists for an eShopOnWeb user.
/// </summary>
public sealed record MaxioCustomerInfo
{
    /// <summary>
    /// Unique customer reference; used for idempotent lookup/creation.
    /// </summary>
    public required string Reference { get; init; }

    public required string FirstName { get; init; }

    public required string LastName { get; init; }

    public required string Email { get; init; }

    public string? Organization { get; init; }
}