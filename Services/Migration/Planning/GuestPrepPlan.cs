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

using System.Text.Json.Serialization;

namespace BareProx.Services.Migration.Planning;

// Versioned assessment contracts. D3 persists normalized revisions; workers
// still execute their existing bundled route until D4 is separately approved.
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum GuestPrepProvider { Windows, Linux }
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum GuestPrepPhase { BeforeShutdown, FinalCutover, AfterFirstBoot }
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum GuestPrepAssessment { Ready, Needed, Unsupported, UnknownUnsafe }
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum GuestPrepExecutionState { NotRun, AlreadySatisfied, Skipped, Changed, Warning, Failed, Verified }
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum GuestPrepOperation
{
    InjectVirtioScsi, OnlineDisks, InstallGuestAgentAndDrivers,
    UninstallVmwareTools, PreserveIpAddresses, RemoveUnwantedHardware, RemoveVmci,
    RemoveVmciAfterFirstBoot, EnableHa
}

public sealed record GuestPrepSourceBinding(
    string VcenterAuthority, string VcenterVmId, string BiosUuid,
    // Discovery is vCenter-bound. Canonical VMX binding is mandatory at the
    // future queue-plan boundary; a missing value never authorizes execution.
    string? CanonicalVmxPath = null);

public sealed record GuestPrepOperationPlan(
    GuestPrepOperation Operation, bool Selected, GuestPrepPhase Phase,
    GuestPrepAssessment Assessment, string ReasonCode,
    IReadOnlyList<string> Preconditions);

public sealed record GuestPrepPlan(
    int SchemaVersion, GuestPrepProvider Provider, string ProviderVersion,
    GuestPrepSourceBinding Source, string DiscoveryReceiptId,
    DateTimeOffset ObservedAtUtc, string SourceFingerprint,
    string TargetFingerprint, bool SourceShutdownAuthorized,
    IReadOnlyList<GuestPrepOperationPlan> Operations)
{
    public const int CurrentSchemaVersion = 1;
}

public sealed record GuestPrepOperationResult(
    GuestPrepOperation Operation, GuestPrepExecutionState State,
    string ReasonCode, DateTimeOffset ObservedAtUtc);

// Compatibility bridge for the existing fixed workers. A checkbox selection
// that differs from their actual bundle must never be silently ignored.
// Remove this restriction only when a durable DB plan drives each operation.
public static class GuestPrepBundledSelection
{
    public static IReadOnlyList<string> Windows { get; } = Array.AsReadOnly(new[]
    {
        nameof(GuestPrepOperation.InjectVirtioScsi), nameof(GuestPrepOperation.OnlineDisks),
        nameof(GuestPrepOperation.InstallGuestAgentAndDrivers), nameof(GuestPrepOperation.UninstallVmwareTools),
        nameof(GuestPrepOperation.PreserveIpAddresses), nameof(GuestPrepOperation.RemoveUnwantedHardware),
        nameof(GuestPrepOperation.RemoveVmci)
    });
    public static IReadOnlyList<string> Linux { get; } = Array.AsReadOnly(new[]
    {
        nameof(GuestPrepOperation.InjectVirtioScsi), nameof(GuestPrepOperation.InstallGuestAgentAndDrivers),
        nameof(GuestPrepOperation.PreserveIpAddresses)
    });
    public static IReadOnlyList<string> FirstBoot { get; } = Array.AsReadOnly(new[]
    {
        nameof(GuestPrepOperation.OnlineDisks), nameof(GuestPrepOperation.PreserveIpAddresses),
        nameof(GuestPrepOperation.RemoveUnwantedHardware), nameof(GuestPrepOperation.RemoveVmciAfterFirstBoot),
        nameof(GuestPrepOperation.EnableHa)
    });
    public static GuestPrepPhase Phase(GuestPrepOperation operation) =>
        FirstBoot.Contains(operation.ToString(), StringComparer.Ordinal)
            ? GuestPrepPhase.AfterFirstBoot : GuestPrepPhase.BeforeShutdown;

    public static bool Matches(IReadOnlyList<string> selected, bool linux)
    {
        var expected = linux ? Linux : Windows;
        if (linux && selected.Contains(nameof(GuestPrepOperation.EnableHa), StringComparer.Ordinal))
            expected = Linux.Append(nameof(GuestPrepOperation.EnableHa)).ToArray();
        return selected.Count == expected.Count &&
            selected.Distinct(StringComparer.Ordinal).Count() == selected.Count &&
            expected.All(operation => selected.Contains(operation, StringComparer.Ordinal));
    }
}

