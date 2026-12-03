using System;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.PublicApi.Studio;

internal static class StudioStore
{
    /// <summary>The store refused a claim because the key already exists (SQL Server or the in-memory provider).</summary>
    public static bool IsDuplicate(Exception ex) =>
        ex is DbUpdateException || ex is ArgumentException || ex is InvalidOperationException;

    /// <summary>Total time one request may take, and so how long a second identical request waits for the first.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);
    /// <summary>A claim left unsettled this long belongs to a request that died.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(60);

    public static string Normalize(string userName) => userName.Trim().ToUpperInvariant();
}
