using System;
using System.IO;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// Supplies the SQL Server provider to EF tooling without opening a connection.
/// </summary>
public sealed class AppIdentityDbContextFactory : IDesignTimeDbContextFactory<AppIdentityDbContext>
{
    public AppIdentityDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__IdentityConnection")
            ?? ReadConnectionString(Path.Combine(Directory.GetCurrentDirectory(), "src", "PublicApi", "appsettings.json"))
            ?? ReadConnectionString(Path.Combine(Directory.GetCurrentDirectory(), "appsettings.json"));
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("Configure ConnectionStrings:IdentityConnection before using EF migration tools.");
        }

        var options = new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseSqlServer(connectionString)
            .Options;

        return new AppIdentityDbContext(options);
    }

    private static string? ReadConnectionString(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.TryGetProperty("ConnectionStrings", out var connectionStrings) &&
               connectionStrings.TryGetProperty("IdentityConnection", out var identityConnection)
            ? identityConnection.GetString()
            : null;
    }
}
