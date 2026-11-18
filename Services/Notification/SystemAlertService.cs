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

using System.Globalization;
using System.Threading.Channels;
using BareProx.Data;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Notifications;

public enum AlertSeverity { Info, Warning, Error, Critical }

public static class SystemAlertTopics
{
    public const string ClusterQuorum = "cluster-quorum";
    public const string NodeOffline = "node-offline";
    public const string NodeMaintenance = "node-maintenance";
    public const string Recovery = "recovery";
    public const string StorageUnavailable = "storage-unavailable";
    public const string StorageCapacity = "storage-capacity";
    public const string SignInFailure = "sign-in-failure";
    public const string AccountLockout = "account-lockout";
    public const string Other = "other";

    public static readonly (string Key, string Label)[] Choices =
    [
        (ClusterQuorum, "Proxmox quorum lost / cluster unreachable"),
        (NodeOffline, "Proxmox nodes offline / cluster degraded"),
        (NodeMaintenance, "Proxmox HA node maintenance"),
        (Recovery, "Cluster and maintenance recovery"),
        (StorageUnavailable, "Proxmox datastores unavailable"),
        (StorageCapacity, "Proxmox datastore capacity"),
        (SignInFailure, "Failed BareProx sign-ins"),
        (AccountLockout, "Account lockouts"),
        (Other, "Other system alerts")
    ];

    private static readonly HashSet<string> Keys = Choices.Select(choice => choice.Key)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<string> Read(string? stored) =>
        stored is null
            ? Choices.Select(choice => choice.Key).ToArray()
            : stored.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(Keys.Contains).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public static string Write(IEnumerable<string>? selected) =>
        string.Join(",", (selected ?? []).Where(Keys.Contains).Distinct(StringComparer.OrdinalIgnoreCase));

    public static bool Enabled(string? stored, string topic) =>
        Read(stored).Contains(topic, StringComparer.OrdinalIgnoreCase);
}

public sealed class SystemAlertService(IServiceScopeFactory scopes, IAppTimeZoneService timeZone,
    ILogger<SystemAlertService> logger)
    : BackgroundService
{
    private static readonly TimeSpan DeliveryRetryDelay = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan FailedSignInInterval = TimeSpan.FromMinutes(5);
    public const double CapacityWarningPercent = 80;

    private readonly Channel<Alert> _alerts = Channel.CreateBounded<Alert>(new BoundedChannelOptions(512)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.Wait
    });
    private readonly Dictionary<string, Delivery> _deliveries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _lockouts = new(StringComparer.Ordinal);
    private long _nextFailedSignIn;

    public void Observe(string key, AlertSeverity severity, string title, string message,
        string topic = SystemAlertTopics.Other) =>
        _alerts.Writer.TryWrite(new Alert(key, severity, title, message, false, Topic: topic));

    // A recovery email is sent only for an issue observed in this process.
    public void Resolve(string key, string title, string message) =>
        _alerts.Writer.TryWrite(new Alert(key, AlertSeverity.Info, title, message, false,
            Topic: SystemAlertTopics.Recovery, Recovery: true));

    public void Clear(string key) =>
        _alerts.Writer.TryWrite(new Alert(key, AlertSeverity.Info, string.Empty, string.Empty, false));

    public void SignInFailed(string username, string clientIp, string stage)
    {
        var now = Environment.TickCount64;
        var next = Interlocked.Read(ref _nextFailedSignIn);
        if ((next == 0 || now >= next) &&
            Interlocked.CompareExchange(ref _nextFailedSignIn, now + (long)FailedSignInInterval.TotalMilliseconds, next) == next)
        {
            if (!_alerts.Writer.TryWrite(new Alert("failed-password", AlertSeverity.Warning, "Failed BareProx sign-in",
                $"A BareProx sign-in attempt was rejected ({stage}) for username: {username}.\nClient IP: {clientIp}.\nAdditional failures may occur within the five-minute notification interval.", true,
                Topic: SystemAlertTopics.SignInFailure)))
            {
                Interlocked.Exchange(ref _nextFailedSignIn, 0);
            }
        }
    }

    public void AccountLockedOut(string userId, string userName, DateTimeOffset lockoutEnd,
        string clientIp) =>
        _alerts.Writer.TryWrite(new Alert(userId, AlertSeverity.Error, "BareProx account locked out",
            $"The account {userName} was locked after failed sign-in attempts.\nClient IP of triggering attempt: {clientIp}.", true, lockoutEnd,
            Topic: SystemAlertTopics.AccountLockout));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var alert in _alerts.Reader.ReadAllAsync(stoppingToken))
        {
            if (alert.Title.Length == 0)
            {
                _deliveries.Remove(alert.Key);
                continue;
            }

            var now = DateTimeOffset.UtcNow;
            if (alert.LockoutEnd is DateTimeOffset lockoutEnd)
            {
                foreach (var expired in _lockouts.Where(x => x.Value <= now).Select(x => x.Key).ToArray())
                    _lockouts.Remove(expired);
                if (_lockouts.TryGetValue(alert.Key, out var notifiedEnd) && notifiedEnd == lockoutEnd)
                    continue;
                _lockouts[alert.Key] = lockoutEnd;
            }

            if (alert.Recovery && !_deliveries.Remove(alert.Key))
                continue;

            // A different offline node/maintenance state merits a new alert.
            // Capacity percentage fluctuations must not generate an email per sample.
            var detail = alert.Topic is SystemAlertTopics.NodeOffline or SystemAlertTopics.NodeMaintenance
                or SystemAlertTopics.ClusterQuorum ? alert.Message : string.Empty;
            var condition = (alert.Title, alert.Severity, detail);
            if (!alert.Recovery && !alert.OneOff && _deliveries.TryGetValue(alert.Key, out var previous) &&
                previous.Condition == condition && previous.NextAttempt > now)
                continue;

            try
            {
                var sent = await SendAsync(alert, stoppingToken);
                if (!alert.OneOff && !alert.Recovery)
                    _deliveries[alert.Key] = new Delivery(condition, sent ? DateTimeOffset.MaxValue : now + DeliveryRetryDelay);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Unable to deliver system alert {Title}", alert.Title);
                if (!alert.OneOff && !alert.Recovery)
                    _deliveries[alert.Key] = new Delivery(condition, now + DeliveryRetryDelay);
            }
        }
    }

    private async Task<bool> SendAsync(Alert alert, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbFactory>();
        await using var db = await dbFactory.CreateAsync(ct);
        var settings = await db.EmailSettings.AsNoTracking().SingleOrDefaultAsync(e => e.Id == 1, ct);
        if (settings is null || !settings.Enabled || !settings.OnWarnings ||
            !SystemAlertTopics.Enabled(settings.AlertTopics, alert.Topic))
            return false;
        if (Enum.TryParse<AlertSeverity>(settings.MinSeverity, true, out var minimum) &&
            (int)alert.Severity < (int)minimum)
            return false;

        var recipients = (settings.DefaultRecipients ?? string.Empty)
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        var sender = scope.ServiceProvider.GetRequiredService<IEmailSender>();
        // The time the event was observed, in the application time zone (Settings).
        var zone = timeZone.AppTimeZone;
        var local = TimeZoneInfo.ConvertTime(alert.ObservedUtc, zone);
        var when = local.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " " +
            zone.Id + " (UTC" + local.ToString("zzz", CultureInfo.InvariantCulture) + ")";
        var status = alert.Recovery ? "Recovered" : alert.Severity.ToString();
        var topicName = SystemAlertTopics.Choices
            .FirstOrDefault(choice => string.Equals(choice.Key, alert.Topic, StringComparison.OrdinalIgnoreCase))
            .Label ?? alert.Topic;
        var details = new (string Label, string Value)[]
        {
            ("Category", topicName),
            ("Status", status),
            ("Observed at", when)
        };
        var email = NotificationEmailTemplate.Build(
            category: "System notification",
            title: alert.Title,
            status: status,
            summary: alert.Recovery
                ? "A previously reported system condition has recovered."
                : "BareProx detected a system condition that may require your attention.",
            details: details,
            notes: alert.Message);
        var delivered = false;
        foreach (var recipient in recipients)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                await sender.SendAsync(recipient, $"BareProx [{status}] {alert.Title}",
                    email.Html, email.PlainText, timeout.Token);
                delivered = true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not send system alert {Title} to a configured recipient", alert.Title);
            }
        }
        return delivered;
    }

    private sealed record Alert(string Key, AlertSeverity Severity, string Title, string Message,
        bool OneOff, DateTimeOffset? LockoutEnd = null,
        string Topic = SystemAlertTopics.Other, bool Recovery = false)
    {
        public DateTimeOffset ObservedUtc { get; } = DateTimeOffset.UtcNow;
    }
    private sealed record Delivery((string Title, AlertSeverity Severity, string Detail) Condition, DateTimeOffset NextAttempt);
}
