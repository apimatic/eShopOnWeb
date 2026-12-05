using System;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// One record per thing the studio integration must do at most once. The primary key is the claim:
/// a second insert of the same key is refused by the store, before Mindbody is called.
/// <list type="bullet">
/// <item><c>client:{user}</c> the studio client of a shopper</item>
/// <item><c>book:class:{user}:{classId}</c>, <c>book:appt:{user}:{sessionType}:{startTicks}</c> a booking</item>
/// <item><c>cancel:class:{visitId}</c>, <c>cancel:appt:{appointmentId}</c> a cancellation</item>
/// </list>
/// </summary>
public class StudioRecord
{
    public string Key { get; set; } = "";
    public string Kind { get; set; } = "";
    public string OwnerKey { get; set; } = "";
    public string State { get; set; } = StudioStates.Claimed;
    /// <summary>Mindbody's id: client id, visit id or appointment id.</summary>
    public string? MindbodyId { get; set; }
    public string? ClientId { get; set; }
    /// <summary>Booking details needed later (class id, session type, start) as JSON.</summary>
    public string? Data { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
}

public static class StudioStates
{
    public const string Claimed = "Claimed";     // claim made, Mindbody call under way
    public const string Done = "Done";           // client created / booking made / cancellation done
    public const string Cancelled = "Cancelled"; // a booking the shopper cancelled
    public const string Unknown = "Unknown";     // the connection failed after Mindbody may have acted
}

public static class StudioKinds
{
    public const string Client = "client";
    public const string ClassBooking = "book-class";
    public const string AppointmentBooking = "book-appt";
    public const string ClassCancel = "cancel-class";
    public const string AppointmentCancel = "cancel-appt";
}

public class StudioContext : DbContext
{
    public StudioContext(DbContextOptions<StudioContext> options) : base(options) { }

    public DbSet<StudioRecord> Records => Set<StudioRecord>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        builder.Entity<StudioRecord>(e =>
        {
            e.ToTable("StudioRecords");
            e.HasKey(r => r.Key);
            e.Property(r => r.Key).HasMaxLength(300);
            e.Property(r => r.Kind).HasMaxLength(40).IsRequired();
            e.Property(r => r.OwnerKey).HasMaxLength(300).IsRequired();
            e.Property(r => r.State).HasMaxLength(20).IsRequired();
            e.Property(r => r.MindbodyId).HasMaxLength(100);
            e.Property(r => r.ClientId).HasMaxLength(100);
            e.HasIndex(r => new { r.Kind, r.MindbodyId });
        });
    }

    /// <summary>Creates the table when it is missing (the catalog's own migrations are left untouched).</summary>
    public void EnsureStudioTables()
    {
        if (!Database.IsRelational())
        {
            Database.EnsureCreated();
            return;
        }

        var creator = Database.GetService<IRelationalDatabaseCreator>();
        if (!creator.Exists()) return; // the catalog migration creates the database; created tables follow on the next start
        try
        {
            creator.CreateTables();
        }
        catch (Exception) when (TableExists())
        {
            // another instance (or an earlier start) already made it
        }
    }

    private bool TableExists()
    {
        try
        {
            _ = Records.AsNoTracking().Take(1).ToList();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
