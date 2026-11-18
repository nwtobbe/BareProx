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

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Models;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Resolves the original attempt's changed-MAC mapping, using durable
/// VMware GuestPrep evidence. Destination verification uses the same ordinary
/// QGA OS and network-get-interfaces checks as the unchanged-MAC path.
/// This class never executes a guest script or changes QGA permissions.
/// </summary>
internal static class NativeLinuxMacDestinationVerifier
{
    private const string Root = "/var/lib/bareprox/native-linux/";
    private const string PreparationStep = "NativeLinuxPreparation";

    internal static async Task<bool> HasVerifiedMacChangeAsync(
        DbContext db, MigrationQueueItem queue, Guid attemptId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(queue);
        if (queue.Id <= 0 || queue.VmId is not >= 100 || attemptId == Guid.Empty)
            throw new InvalidOperationException(
                "Linux destination MAC proof requires the original queue and attempt.");

        var intentRows = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queue.Id &&
                x.Step == NativeQcow2LinuxPreparationCoordinator.PreparationIntentStep)
            .OrderBy(x => x.Id)
            .Select(x => new { x.Level, x.DataJson })
            .Take(2).ToListAsync(ct).ConfigureAwait(false);
        var preparedRows = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queue.Id && x.Step == PreparationStep)
            .OrderBy(x => x.Id)
            .Select(x => new { x.Level, x.DataJson })
            .Take(2).ToListAsync(ct).ConfigureAwait(false);

        if (intentRows.Count != 1 || preparedRows.Count != 1 ||
            intentRows[0].Level != "Info" || preparedRows[0].Level != "Info" ||
            string.IsNullOrWhiteSpace(intentRows[0].DataJson) ||
            string.IsNullOrWhiteSpace(preparedRows[0].DataJson) ||
            intentRows[0].DataJson!.Length > 32 * 1024 ||
            preparedRows[0].DataJson!.Length > 32 * 1024)
            throw new InvalidDataException(
                "Linux MAC verification requires unique original GuestPrep intent and completion receipts.");

        NativeQcow2LinuxPreparationCoordinator.PreparationIntent? intent;
        NativeQcow2LinuxAutomationHandoffService.PreparationEvidence? prepared;
        try
        {
            intent = ReadExact<
                NativeQcow2LinuxPreparationCoordinator.PreparationIntent>(
                    intentRows[0].DataJson!);
            prepared = ReadExact<
                NativeQcow2LinuxAutomationHandoffService.PreparationEvidence>(
                    preparedRows[0].DataJson!);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException(
                "Linux destination MAC proof contains invalid original preparation records.", error);
        }

        var fingerprint = NativeQcow2LinuxAutomationHandoffService.Fingerprint(queue);
        if (intent is null || prepared is null ||
            intent.SchemaVersion != 1 ||
            intent.AttemptId != attemptId || prepared.AttemptId != attemptId ||
            intent.QueueId != queue.Id || prepared.QueueId != queue.Id ||
            intent.VmId != queue.VmId || prepared.Vmid != queue.VmId ||
            intent.VcenterVmId != prepared.VcenterVmId ||
            intent.BiosUuid != prepared.BiosUuid ||
            intent.BiosUuid != NativeVmwarePowerGuard.NormalizeBiosUuid(queue.Uuid) ||
            intent.VmxPath != queue.VmxPath || prepared.VmxPath != queue.VmxPath ||
            intent.QueueFingerprint != fingerprint ||
            prepared.QueueFingerprint != fingerprint ||
            prepared.OriginalGuestProcessExitCode != 0 ||
            prepared.OriginalGuestProcessId <= 0 ||
            intent.SourceMacAddresses is null ||
            intent.DestinationMacAddresses is null ||
            prepared.MacAddresses is null ||
            intent.SourceMacAddresses.Length is < 1 or > 32 ||
            intent.SourceMacAddresses.Length != intent.DestinationMacAddresses.Length ||
            !intent.DestinationMacAddresses.SequenceEqual(
                prepared.MacAddresses, StringComparer.Ordinal) ||
            !ExactMacs(intent.SourceMacAddresses) ||
            !ExactMacs(intent.DestinationMacAddresses))
            throw new InvalidDataException(
                "Linux MAC proof does not belong to the original validated source-to-target NIC attempt.");

        bool changed = intent.SourceMacAddresses
            .Where((mac, index) => mac != intent.DestinationMacAddresses[index])
            .Any();
        if (!changed) return false;

        // A destination identity owned by another source adapter would
        // make the first-boot hardware evidence ambiguous, even with unique
        // source and destination arrays.
        for (var i = 0; i < intent.SourceMacAddresses.Length; i++)
            for (var j = 0; j < intent.SourceMacAddresses.Length; j++)
                if (i != j &&
                    intent.DestinationMacAddresses[i] == intent.SourceMacAddresses[j])
                    throw new InvalidDataException(
                        "Linux MAC transition swaps an existing source NIC identity.");

        string receiptPath = prepared.GuestReceiptPath;
        if (receiptPath is null || !receiptPath.StartsWith(Root, StringComparison.Ordinal) ||
            !receiptPath.EndsWith(".ready", StringComparison.Ordinal) ||
            receiptPath.Length != Root.Length + 32 + ".ready".Length)
            throw new InvalidDataException("Linux MAC proof has no canonical source GuestPrep receipt.");
        var token = receiptPath.Substring(Root.Length, 32);
        if (token.Any(c => !(c >= '0' && c <= '9' || c >= 'a' && c <= 'f')))
            throw new InvalidDataException("Linux MAC proof has a noncanonical GuestPrep nonce.");

        // The original source/target MAC table and attempt identity have
        // already been pinned in the durable GuestPrep receipt. Do not launch
        // a second guest-exec proof or change qemu-ga RPC permissions.
        // The caller uses the normal read-only QGA network-get-interfaces
        // verifier to ensure each mapped destination MAC has its expected IP.
        return true;
    }

    private static T? ReadExact<T>(string text) where T : class
    {
        using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 16 });
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            document.RootElement.EnumerateObject().GroupBy(
                x => x.Name, StringComparer.OrdinalIgnoreCase)
                .Any(group => group.Count() != 1))
            throw new InvalidDataException("Linux original preparation JSON is ambiguous.");
        return document.RootElement.Deserialize<T>();
    }

    private static bool ExactMacs(string[] macs) =>
        macs.Distinct(StringComparer.Ordinal).Count() == macs.Length &&
        macs.All(mac => mac is { Length: 17 } &&
            mac.Select((c, i) => new { Character = c, Index = i })
                .All(pair => pair.Index % 3 == 2
                    ? pair.Character == ':'
                    : pair.Character >= '0' && pair.Character <= '9' ||
                      pair.Character >= 'a' && pair.Character <= 'f'));
}
