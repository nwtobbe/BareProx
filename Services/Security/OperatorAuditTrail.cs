/*
 * BareProx - Backup and Restore Automation for Proxmox using NetApp
 *
 * Copyright (C) 2025-2026 Tobias Modig
 *
 * This file is part of BareProx.
 *
 * BareProx is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Affero General Public License as published by
 * the Free Software Foundation, version 3.
 *
 * BareProx is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU Affero General Public License for more details.
 *
 * You should have received a copy of the GNU Affero General Public License
 * along with BareProx. If not, see <https://www.gnu.org/licenses/>.
 */

using System.Data.Common;
using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Data.Sqlite;

namespace BareProx.Services.Security;

public sealed partial class OperatorAuditTrail(string path, ILogger<OperatorAuditTrail> logger)
{
    private const int PageSize = 50;
    private const string EntryColumns =
        "Id, OccurredUtc, ActorId, UserName, Operation, Target, Method, Status, Outcome, RequestId, ClientIp";
    private static readonly object SignedInKey = new();
    private static readonly object FailedSignInKey = new();
    private static readonly object TargetKey = new();
    private static readonly object OutcomeKey = new();
    private readonly SemaphoreSlim schemaGate = new(1, 1);
    private readonly string connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = path, DefaultTimeout = 3
    }.ToString();
    private volatile bool initialized;

    private sealed record Actor(string Id, string Name);
    public sealed record Entry(long Id, DateTimeOffset OccurredUtc, string ActorId, string UserName,
        string Action, string Target, string Method, int Status, string Outcome, string RequestId,
        string ClientIp);
    public sealed record Page(IReadOnlyList<Entry> Entries, string Search, long? Before,
        long? NextBefore, bool Unavailable = false);

    internal static void MarkSignIn(HttpContext http, ClaimsPrincipal principal)
    {
        if (GetActor(principal) is { } actor)
            http.Items[SignedInKey] = actor;
    }

    // Failed authentication has no authenticated ClaimsPrincipal. Record the
    // attempted username, not a fabricated authenticated identity.
    internal static void MarkFailedSignIn(HttpContext http, string username,
        string? knownUserId, string outcome)
    {
        http.Items[FailedSignInKey] = new Actor(
            Bounded(knownUserId),
            Bounded(string.IsNullOrWhiteSpace(username) ? "(missing username)" : username));
        http.Items[OutcomeKey] = Bounded(outcome);
    }

    // Only the actual transport peer can be trusted by default. Never use
    // client-controlled X-Forwarded-For without explicitly trusted proxy setup.
    internal static string ClientIpAddress(HttpContext http)
    {
        var address = http.Connection.RemoteIpAddress;
        if (address is null) return "unknown";
        return address.IsIPv4MappedToIPv6 ? address.MapToIPv4().ToString() : address.ToString();
    }

    internal static void SetTarget(HttpContext http, string target) => http.Items[TargetKey] = target;
    internal static void SetOutcome(HttpContext http, string outcome) => http.Items[OutcomeKey] = outcome;

    internal async Task ObserveAsync(HttpContext http, RequestDelegate next)
    {
        if (http.Request.Method is not ("POST" or "PUT" or "PATCH" or "DELETE") ||
            DescribeAction(http) is not { } action)
        {
            await next(http);
            return;
        }

        var actor = GetActor(http.User);
        int? failedStatus = null;
        try { await next(http); }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
            failedStatus = 499;
            throw;
        }
        catch
        {
            failedStatus = StatusCodes.Status500InternalServerError;
            throw;
        }
        finally
        {
            var signedIn = http.Items.TryGetValue(SignedInKey, out var value) ? value as Actor : null;
            var attempted = http.Items.TryGetValue(FailedSignInKey, out var failedValue)
                ? failedValue as Actor : null;
            if ((signedIn ?? attempted ?? actor) is { } operatorIdentity)
            {
                var status = failedStatus ?? http.Response.StatusCode;
                var outcome = signedIn is not null && action == "Sign in" && status < 400
                    ? "Signed in"
                    : status < 400 && http.Items.TryGetValue(OutcomeKey, out var outcomeValue) &&
                        outcomeValue is string explicitOutcome ? explicitOutcome : DescribeOutcome(http, status);
                var target = http.Items.TryGetValue(TargetKey, out var targetValue) && targetValue is string explicitTarget
                    ? explicitTarget : RouteTarget(http);
                await RecordAsync(new Entry(0, DateTimeOffset.UtcNow, operatorIdentity.Id, operatorIdentity.Name,
                    Bounded(action), Bounded(target), http.Request.Method, status, outcome,
                    Bounded(http.TraceIdentifier), ClientIpAddress(http)));
            }
        }
    }

    // Console recovery runs outside HTTP middleware; its audit write is mandatory.
    internal Task RecordLocalRecoveryAsync(string operation, IdentityUser target,
        string outcome, int status) =>
        RecordAsync(new Entry(0, DateTimeOffset.UtcNow,
            Bounded("local-system-administrator"), Bounded(Environment.UserName),
            Bounded(operation), Bounded($"User {target.UserName} ({target.Id})"),
            "LOCAL-CONSOLE", status, Bounded(outcome),
            Bounded(Guid.NewGuid().ToString("N")), "local"), requirePersistence: true);

    private async Task RecordAsync(Entry entry, bool requirePersistence = false)
    {
        logger.Log(entry.Status >= 400 || (entry.Action == "Sign in" && entry.Outcome != "Signed in") ||
                   entry.Outcome is "Access denied" or "Rejected"
                ? LogLevel.Warning : LogLevel.Information,
            "RBAC AUDIT user={UserName} actor={ActorId} action={Action} target={Target} method={Method} status={Status} outcome={Outcome} ip={ClientIp} request={RequestId}",
            entry.UserName, entry.ActorId, entry.Action, entry.Target, entry.Method,
            entry.Status, entry.Outcome, entry.ClientIp, entry.RequestId);

        // Keep the completion record even when the browser disconnects.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await using var db = new SqliteConnection(connectionString);
            await db.OpenAsync(timeout.Token);
            await EnsureSchemaAsync(db, timeout.Token);
            await using var sql = db.CreateCommand();
            sql.CommandText = """
                INSERT INTO OperatorAudit
                    (OccurredUtc, ActorId, UserName, Operation, Target, Method, Status, Outcome, RequestId, ClientIp)
                VALUES ($utc, $actor, $user, $action, $target, $method, $status, $outcome, $request, $ip);
                """;
            sql.Parameters.AddWithValue("$utc", entry.OccurredUtc.ToUnixTimeMilliseconds());
            sql.Parameters.AddWithValue("$actor", entry.ActorId);
            sql.Parameters.AddWithValue("$user", entry.UserName);
            sql.Parameters.AddWithValue("$action", entry.Action);
            sql.Parameters.AddWithValue("$target", entry.Target);
            sql.Parameters.AddWithValue("$method", entry.Method);
            sql.Parameters.AddWithValue("$status", entry.Status);
            sql.Parameters.AddWithValue("$outcome", entry.Outcome);
            sql.Parameters.AddWithValue("$request", entry.RequestId);
            sql.Parameters.AddWithValue("$ip", entry.ClientIp);
            await sql.ExecuteNonQueryAsync(timeout.Token);
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException
            or OperationCanceledException)
        {
            logger.LogError("Audit database write failed for request {RequestId} ({ErrorType}). See its RBAC AUDIT entry in the system log.",
                entry.RequestId, error.GetType().Name);
            if (requirePersistence) throw;
        }
    }

    internal async Task<Page> ReadAsync(string? search, long? before, CancellationToken ct)
    {
        var term = Bounded(search?.Trim()).ToLowerInvariant();
        var rows = new List<Entry>(PageSize + 1);
        try
        {
            await using var db = new SqliteConnection(connectionString);
            await db.OpenAsync(ct);
            await EnsureSchemaAsync(db, ct);
            await using var sql = db.CreateCommand();
            sql.CommandText = $"""
                SELECT {EntryColumns}
                FROM OperatorAudit
                WHERE Id < $before AND ($term = '' OR
                    instr(lower(UserName || ' ' || ActorId || ' ' || Operation || ' ' || Target || ' ' ||
                        Outcome || ' ' || Status || ' ' || RequestId || ' ' || ClientIp), $term) > 0)
                ORDER BY Id DESC
                LIMIT $limit;
                """;
            sql.Parameters.AddWithValue("$before", before ?? long.MaxValue);
            sql.Parameters.AddWithValue("$term", term);
            sql.Parameters.AddWithValue("$limit", PageSize + 1);
            await using var reader = await sql.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                rows.Add(ReadEntry(reader));
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
        {
            logger.LogError("Audit database read failed ({ErrorType}).", error.GetType().Name);
            return new Page([], Bounded(search?.Trim()), before, null, Unavailable: true);
        }
        var more = rows.Count > PageSize;
        if (more) rows.RemoveAt(PageSize);
        return new Page(rows, Bounded(search?.Trim()), before, more ? rows[^1].Id : null);
    }

    private static Entry ReadEntry(DbDataReader reader) =>
        new(reader.GetInt64(0), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)),
            reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5),
            reader.GetString(6), reader.GetInt32(7), reader.GetString(8), reader.GetString(9),
            reader.GetString(10));

    private async Task EnsureSchemaAsync(SqliteConnection db, CancellationToken ct)
    {
        if (initialized) return;
        await schemaGate.WaitAsync(ct);
        try
        {
            if (initialized) return;
            await using var sql = db.CreateCommand();
            sql.CommandText = """
                PRAGMA journal_mode = WAL;
                CREATE TABLE IF NOT EXISTS OperatorAudit (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    OccurredUtc INTEGER NOT NULL,
                    ActorId TEXT NOT NULL,
                    UserName TEXT NOT NULL,
                    Operation TEXT NOT NULL,
                    Target TEXT NOT NULL,
                    Method TEXT NOT NULL,
                    Status INTEGER NOT NULL,
                    Outcome TEXT NOT NULL,
                    RequestId TEXT NOT NULL,
                    ClientIp TEXT NOT NULL DEFAULT ''
                );
                CREATE INDEX IF NOT EXISTS IX_OperatorAudit_OccurredUtc ON OperatorAudit (OccurredUtc);
                """;
            await sql.ExecuteNonQueryAsync(ct);
            // Existing audit databases are preserved and upgraded additively.
            await using var check = db.CreateCommand();
            check.CommandText =
                "SELECT COUNT(*) FROM pragma_table_info('OperatorAudit') WHERE name = 'ClientIp';";
            if (Convert.ToInt64(await check.ExecuteScalarAsync(ct)) == 0)
            {
                await using var upgrade = db.CreateCommand();
                upgrade.CommandText =
                    "ALTER TABLE OperatorAudit ADD COLUMN ClientIp TEXT NOT NULL DEFAULT '';";
                await upgrade.ExecuteNonQueryAsync(ct);
            }
            initialized = true;
        }
        finally { schemaGate.Release(); }
    }

    private static Actor? GetActor(ClaimsPrincipal principal)
    {
        var id = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        return principal.Identity?.IsAuthenticated == true && !string.IsNullOrWhiteSpace(id)
            ? new Actor(Bounded(id), Bounded(principal.Identity.Name ?? id)) : null;
    }

    private static string? DescribeAction(HttpContext http)
    {
        var endpoint = http.GetEndpoint();
        if (endpoint?.Metadata.GetMetadata<ControllerActionDescriptor>() is { } mvc)
        {
            return (mvc.ControllerName + "." + mvc.ActionName) switch
            {
                "MigrationGuest.SourceNetworks" or "Users.ValidatePassword" => null,
                "Migration.RunQueue" => "Play migration queue",
                "Migration.PauseQueue" => "Pause migration queue",
                "Migration.PauseVm" => "Pause VM",
                "Migration.ResumeVm" => "Resume VM",
                "Migration.QueueAdd" or "Migration.BulkTemplateQueueAdd" => "Add VM to migration queue",
                "Migration.BulkTemplateQueueBatch" => "Submit migration template queue job",
                "Migration.QueueEdit" => "Edit queued migration",
                "Migration.QueueRemove" => "Remove queued migration",
                "Migration.QueueRevert" => "Revert migration",
                "MigrationQueueControl.ResumeTimeout" => "Resume migration after timeout",
                "MigrationQueueControl.RequestNativeAttemptStop" => "Request VM stop",
                "MigrationQueueControl.RequestStop" => "Request migration queue stop",
                "MigrationTemplates.Revise" => "Revise migration template",
                "Users.Create" => "Create user",
                "Users.Edit" => "Edit user",
                "Users.Delete" => "Delete user",
                "Users.ChangePassword" => "Change user password",
                "Users.DisableTwoFactor" => "Disable user two-factor authentication",
                "Users.UpdateRolePermissions" => "Update role permissions",
                _ => mvc.ControllerName + " · " + mvc.ActionName
            };
        }
        if (endpoint?.Metadata.GetMetadata<PageActionDescriptor>() is not { } page) return null;
        return page.ViewEnginePath switch
        {
            "/Account/Login" or "/Account/LoginWith2fa" or "/Account/LoginWithRecoveryCode" => "Sign in",
            "/Account/Logout" => "Sign out",
            _ => page.ViewEnginePath
        };
    }

    private static string RouteTarget(HttpContext http)
    {
        foreach (var key in new[] { "queueId", "vmId", "jobId", "templateId", "userId",
            "scheduleId", "clusterId", "hostId", "id" })
        {
            if (!http.Request.RouteValues.TryGetValue(key, out var value)) continue;
            var raw = Convert.ToString(value, CultureInfo.InvariantCulture);
            if (Guid.TryParse(raw, out var guid)) return key + " " + guid.ToString("D");
            if (long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                return key + " " + id.ToString(CultureInfo.InvariantCulture);
        }
        return "";
    }

    private static string DescribeOutcome(HttpContext http, int status)
    {
        if (status == 499) return "Request canceled";
        if (status is 401 or 403) return "Access denied";
        if (status >= 500) return "Server error";
        if (status >= 400) return "Rejected";
        if (status == 202) return "Accepted";
        if (status == 201) return "Created";
        if (status is >= 300 and < 400)
        {
            string location = http.Response.Headers.Location.ToString();
            if (location.Contains("/Identity/Account/AccessDenied", StringComparison.OrdinalIgnoreCase))
                return "Access denied";
            return "Redirected";
        }
        return "Responded";
    }

    private static string Bounded(string? value) => new((value ?? "").Take(256)
        .Select(c => char.IsControl(c) || c is '\u2028' or '\u2029' ||
            char.GetUnicodeCategory(c) == UnicodeCategory.Format ? '�' : c).ToArray());
}
