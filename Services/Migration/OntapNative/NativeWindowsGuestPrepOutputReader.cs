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
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BareProx.GuestPrep.Contracts;

namespace BareProx.Services.Migration.OntapNative;

// Reads the existing GuestPrep report. GuestPrep remains responsible for
// performing its operations and their built-in checks; no second executor
// or independent driver/storage/network verification is introduced here.
internal static class NativeWindowsGuestPrepOutputReader
{
    internal const string LogStep = "NativeWindowsGuestPrepOutput";
    private static readonly string[] InitialStages =
        ["scsi", "verify-scsi", "guest-software", "network-capture", "storage-capture", "firstboot"];
    internal sealed record Stage(string Name, bool Success, int ExitCode);
    // Captures are generated AFTER the original complete staged payload manifest.
    // Read their exact bytes through the already authenticated VMware guest
    // file API before any source shutdown. Keep only bounded SHA/size evidence.
    // Disk count and known DHCPv4 MACs come from the same authenticated
    // capture bytes as the SHA. Historical captures omit these fields.
    internal sealed record Capture(string Name, long ByteLength, string Sha256,
        int? DiskCount = null, string[]? DhcpIpv4SourceMacs = null);
    internal sealed record Output(bool Success, DateTimeOffset UpdatedUtc,
        string Sha256, Stage[] Stages, Capture[]? SourceCaptures = null,
        string[]? SelectedOperations = null, bool DeferredVirtio = false);
    internal sealed record StoredOutput(int SchemaVersion, int QueueItemId, Guid AttemptToken,
        string SourceVcenterVmId, string SourceBiosUuid, long GuestProcessId, int ExitCode,
        DateTimeOffset ProcessStartedAtUtc, DateTimeOffset ProcessCompletedAtUtc,
        string QueueSha256, Output Report);

    internal static bool IsSuccessfulInitial(Output? report) => report is not null && report.Success &&
        report.Sha256 is { Length: 64 } && report.Sha256.All(c => Uri.IsHexDigit(c) && !char.IsLower(c)) &&
        (report.SelectedOperations is null || WindowsGuestPrepSelection.Error(report.SelectedOperations) is null) &&
        report.Stages is not null && report.Stages.All(x => x is not null && x.Success && x.ExitCode == 0) &&
        (report.Stages.Select(x => x.Name).SequenceEqual(ExpectedStages(report.SelectedOperations, report.DeferredVirtio)) ||
         // Historical persisted reports may contain both captures even when
         // they were not selected. Fresh process output is checked strictly
         // by Parse against the new selection-specific stage sequence.
         report.SelectedOperations is not null &&
         report.Stages.Select(x => x.Name).SequenceEqual(report.DeferredVirtio
             ? new[] { "legacy-guest-software", "network-capture", "storage-capture", "firstboot" }
             : InitialStages));

    private static string[] ExpectedStages(IReadOnlyList<string>? selected, bool deferred) =>
        selected is null
            ? (deferred ? ["legacy-guest-software", "network-capture", "storage-capture", "firstboot"] : InitialStages)
            : WindowsGuestPrepSelection.InitialStages(selected, deferred);

    internal static async Task<Output> ReadInitialAsync(HttpClient vcenter,
        HttpClientHandler transferHandler, NativeQcow2WindowsGuestPrepProcessService.Request request,
        NativeQcow2WindowsGuestPrepProcessService.PreparedReceipt process, CancellationToken ct,
        bool allowUntrustedCertificate = false)
    {
        ArgumentNullException.ThrowIfNull(transferHandler);
        NativeWindowsSignedGuestTransferPolicy.Require(
            transferHandler, allowUntrustedCertificate);
        var originalUuid = NativeVmwarePowerGuard.NormalizeBiosUuid(request.ExpectedSourceBiosUuid);
        if (process.GuestProcessId <= 0 || process.VcenterVmId != request.ExactVcenterVmId ||
            process.BiosUuid != originalUuid || process.ProcessStartedAtUtc == default ||
            process.ProcessCompletedAtUtc < process.ProcessStartedAtUtc ||
            process.ProcessCompletedAtUtc > DateTimeOffset.UtcNow.AddMinutes(1) ||
            request.ExactVcenterVmId.Length is < 1 or > 128 ||
            request.ExactVcenterVmId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) ||
            vcenter.BaseAddress is not { Scheme: "https", AbsolutePath: "/", UserInfo.Length: 0, Query.Length: 0, Fragment.Length: 0 } ||
            !vcenter.DefaultRequestHeaders.Contains("vmware-api-session-id"))
            throw new InvalidDataException("GuestPrep output has no matching original VMware process context.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        var vmPath = "/api/vcenter/vm/" + Uri.EscapeDataString(request.ExactVcenterVmId);
        async Task RequireOriginalSourceAsync()
        {
            using var vm = await vcenter.GetAsync(vmPath, token).ConfigureAwait(false);
            vm.EnsureSuccessStatusCode();
            using var state = JsonDocument.Parse(await ReadBoundedAsync(vm, 2 * 1024 * 1024, token).ConfigureAwait(false));
            var root = state.RootElement;
            if (!root.TryGetProperty("identity", out var identity) ||
                !identity.TryGetProperty("bios_uuid", out var bios) || bios.ValueKind != JsonValueKind.String ||
                NativeVmwarePowerGuard.NormalizeBiosUuid(bios.GetString()) != originalUuid ||
                !root.TryGetProperty("power_state", out var power) || power.GetString() != "POWERED_ON")
                throw new InvalidDataException("GuestPrep report source VM identity changed.");
        }
        // The result and captures are read as one bundle from the original VM.
        await RequireOriginalSourceAsync().ConfigureAwait(false);
        // Guest credentials/session headers remain on authenticated vCenter.
        // The signed file client never receives them and never redirects.
        using var transfer = new HttpClient(transferHandler, disposeHandler: false)
            { Timeout = TimeSpan.FromSeconds(60) };
        async Task<byte[]> ReadGuestFileAsync(string guestFile, int maxBytes)
        {
            using var spec = new StringContent(JsonSerializer.Serialize(new
            {
                credentials = new { type = "USERNAME_PASSWORD", user_name = request.GuestUsername,
                    password = request.GuestPassword, interactive_session = false },
                spec = new { path = @"C:\ProgramData\BareProx\Staging\" + guestFile }
            }), Encoding.UTF8, "application/json");
            using var response = await vcenter.PostAsync(
                vmPath + "/guest/filesystem?action=create", spec, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var urlText = JsonSerializer.Deserialize<string>(
                await ReadBoundedAsync(response, 8192, token).ConfigureAwait(false))
                ?? throw new InvalidDataException("Original GuestPrep file transfer URL is missing.");
            urlText = urlText.Replace("https://*/",
                "https://" + vcenter.BaseAddress!.Authority + "/", StringComparison.Ordinal);
            if (!Uri.TryCreate(urlText, UriKind.Absolute, out var url) ||
                url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length != 0 ||
                url.Fragment.Length != 0 || url.AbsolutePath.Length is < 2 or > 1024)
                throw new InvalidDataException("Original GuestPrep signed file URL is invalid.");
            using var downloaded = await transfer.GetAsync(
                url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            downloaded.EnsureSuccessStatusCode();
            return await ReadBoundedAsync(downloaded, maxBytes, token).ConfigureAwait(false);
        }
        var bytes = await ReadGuestFileAsync("autoprep-result.json", 128 * 1024)
            .ConfigureAwait(false);
        var output = Parse(bytes, process, request.SelectedOperations, request.DeferVirtio);
        if (!output.Success)
        {
            await RequireOriginalSourceAsync().ConfigureAwait(false);
            return output; // Preserve genuine failure-stage output without requesting later captures.
        }

        var captures = new List<Capture>(2);
        foreach (var (name, file) in new[]
        {
            ("network", "network.json"), ("storage", "storage.json")
        })
        {
            // Read only artifacts produced by a verified stage in this
            // original execution. A stale unselected capture is not evidence.
            if (!output.Stages.Any(stage => stage.Name == name + "-capture"))
                continue;
            var captured = await ReadGuestFileAsync(file, 8 * 1024 * 1024)
                .ConfigureAwait(false);
            using var json = JsonDocument.Parse(captured, new JsonDocumentOptions { MaxDepth = 48 });
            var root = json.RootElement;
            Unique(root);
            int? sourceDiskCount = null;
            string[]? dhcpIpv4SourceMacs = null;
            if (name == "network")
            {
                if (!root.TryGetProperty("NetworkAdaptersByMac", out var adapters) ||
                    adapters.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Original source network capture has no recognized NIC map.");
                // Capture-network groups adapters under normalized MAC keys.
                // Check that each signed-file-read key actually identifies
                // its contained NICs, and reject case-aliased JSON keys that
                // Windows PowerShell could otherwise interpret differently.
                Unique(adapters);
                int groups = 0;
                var dhcpMacs = new List<string>();
                foreach (var group in adapters.EnumerateObject())
                {
                    var mac = group.Name;
                    if (mac.Length != 17 ||
                        Enumerable.Range(0, 17).Any(i =>
                            i % 3 == 2 ? mac[i] != ':' : !Uri.IsHexDigit(mac[i])) ||
                        group.Value.ValueKind != JsonValueKind.Array ||
                        group.Value.GetArrayLength() == 0)
                        throw new InvalidDataException(
                            "Original source network capture has an invalid MAC group.");
                    foreach (var nic in group.Value.EnumerateArray())
                    {
                        // A nested alias can make the guest and the signed
                        // source reader disagree on which NIC field was used.
                        Unique(nic);
                        if (nic.ValueKind != JsonValueKind.Object ||
                            !nic.TryGetProperty("MacAddress", out var nicMac) ||
                            nicMac.ValueKind != JsonValueKind.String ||
                            !string.Equals(nicMac.GetString(), mac,
                                StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException(
                                "Original source network capture MAC group disagrees with its NIC.");
                    }
                    if (group.Value.GetArrayLength() == 1 && IsIpv4DhcpEnabled(group.Value[0]))
                        dhcpMacs.Add(mac);
                    groups++;
                }
                if (groups == 0)
                    throw new InvalidDataException(
                        "Original source network capture has no MAC-identified adapters.");
                dhcpIpv4SourceMacs = dhcpMacs.ToArray();
            }
            else
            {
                if (!root.TryGetProperty("Success", out var success) ||
                    success.ValueKind != JsonValueKind.True ||
                    !root.TryGetProperty("Disks", out var disks) ||
                    disks.ValueKind != JsonValueKind.Array ||
                    disks.GetArrayLength() is < 1 or > 4096 ||
                    !root.TryGetProperty("CdDvdDrives", out var optical) ||
                    optical.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("Original source storage capture is incomplete.");
                // The source capture count is only meaningful if it counts
                // distinct, well-formed disk identities. A duplicated or
                // substituted entry must not later make target
                // DisksVerified=N look like N separate source disks.
                // GuestPrep's capture-storage writes these exact fields.
                var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var sourceNumbers = new HashSet<int>();
                foreach (var disk in disks.EnumerateArray())
                {
                    Unique(disk);
                    if (!disk.TryGetProperty("Identity", out var identityField) ||
                        identityField.ValueKind != JsonValueKind.String ||
                        !disk.TryGetProperty("PartitionStyle", out var styleField) ||
                        styleField.ValueKind != JsonValueKind.String ||
                        !disk.TryGetProperty("SourceNumber", out var numberField) ||
                        numberField.ValueKind != JsonValueKind.Number ||
                        !numberField.TryGetInt32(out var sourceNumber) || sourceNumber < 0 ||
                        !disk.TryGetProperty("Partitions", out var partitions) ||
                        partitions.ValueKind != JsonValueKind.Array)
                        throw new InvalidDataException(
                            "Original source storage capture contains an incomplete disk identity.");
                    foreach (var partition in partitions.EnumerateArray())
                        Unique(partition);

                    var identity = identityField.GetString() ?? "";
                    var style = styleField.GetString();
                    bool valid = (style == "GPT" && identity.Length == 40 &&
                            identity.StartsWith("GPT:", StringComparison.OrdinalIgnoreCase) &&
                            Guid.TryParseExact(identity[4..], "D", out var guid) && guid != Guid.Empty) ||
                        (style == "MBR" && identity.Length == 12 &&
                            identity.StartsWith("MBR:", StringComparison.OrdinalIgnoreCase) &&
                            uint.TryParse(identity[4..], NumberStyles.HexNumber,
                                CultureInfo.InvariantCulture, out var signature) && signature != 0);
                    if (!valid || !identities.Add(identity) || !sourceNumbers.Add(sourceNumber))
                        throw new InvalidDataException(
                            "Original source storage capture has invalid or duplicated disk identities.");
                }
                // Uninitialized disks are separate diagnostics only. They
                // have no identity suitable for target storage reconciliation.
                if (root.TryGetProperty("UninitializedDisks", out var rawDisks))
                {
                    if (rawDisks.ValueKind != JsonValueKind.Array ||
                        rawDisks.GetArrayLength() > 4096 - sourceNumbers.Count)
                        throw new InvalidDataException("Invalid uninitialized disk inventory.");
                    foreach (var raw in rawDisks.EnumerateArray())
                    {
                        Unique(raw);
                        if (!raw.TryGetProperty("PartitionStyle", out var rawStyle) ||
                            rawStyle.ValueKind != JsonValueKind.String || rawStyle.GetString() != "RAW" ||
                            !raw.TryGetProperty("SourceNumber", out var rawNumber) ||
                            rawNumber.ValueKind != JsonValueKind.Number ||
                            !rawNumber.TryGetInt32(out var number) || number < 0 ||
                            !sourceNumbers.Add(number))
                            throw new InvalidDataException("Invalid or duplicated uninitialized disk inventory.");
                    }
                }
                sourceDiskCount = identities.Count;
            }
            captures.Add(new Capture(name, captured.LongLength,
                Convert.ToHexString(SHA256.HashData(captured)), sourceDiskCount, dhcpIpv4SourceMacs));
        }
        await RequireOriginalSourceAsync().ConfigureAwait(false);
        return output with { SourceCaptures = captures.ToArray() };
    }

    private static bool IsIpv4DhcpEnabled(JsonElement nic)
    {
        if (!nic.TryGetProperty("IPInterfaces", out var interfaces) ||
            interfaces.ValueKind != JsonValueKind.Array)
            return false;

        var ipv4 = interfaces.EnumerateArray().Where(ip =>
            ip.ValueKind == JsonValueKind.Object &&
            ip.TryGetProperty("AddressFamily", out var family) &&
            family.ValueKind == JsonValueKind.String &&
            family.GetString() == "IPv4").Take(2).ToArray();
        return ipv4.Length == 1 &&
            ipv4[0].TryGetProperty("Dhcp", out var dhcp) &&
            dhcp.ValueKind == JsonValueKind.String &&
            dhcp.GetString() == "Enabled";
    }

    internal static Output Parse(byte[] bytes, NativeQcow2WindowsGuestPrepProcessService.PreparedReceipt process,
        IReadOnlyList<string>? selected = null, bool deferred = false)
    {
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
        var root = doc.RootElement;
        Unique(root);
        var expectedStages = ExpectedStages(selected, deferred);
        if ((root.TryGetProperty("DeferredVirtio", out var deferredFlag) &&
             deferredFlag.ValueKind == JsonValueKind.True) != deferred)
            throw new InvalidDataException("GuestPrep report does not match the requested VirtIO installation phase.");
        if (selected is not null &&
            (root.GetProperty("SelectionVersion").GetInt32() != 2 || root.GetProperty("Phase").GetString() != "Prepare" ||
             !root.GetProperty("SelectedOperations").EnumerateArray().Select(x => x.GetString())
                 .SequenceEqual(WindowsGuestPrepSelection.Parse(WindowsGuestPrepSelection.Canonical(selected)))))
            throw new InvalidDataException("GuestPrep report does not match the requested immutable selection.");
        if (root.TryGetProperty("Mode", out var mode) && mode.GetString() != "Apply")
            throw new InvalidDataException("A GuestPrep plan is not an execution result.");
        bool success = Boolean(root, "Success");
        if (Boolean(root, "ShutdownInitiated") ||
            (root.TryGetProperty("ShutdownRequested", out var shutdown) && shutdown.ValueKind != JsonValueKind.False) ||
            !root.TryGetProperty("UpdatedUtc", out var time) || time.ValueKind != JsonValueKind.String ||
            !DateTimeOffset.TryParse(time.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var updated) ||
            updated.Offset != TimeSpan.Zero || updated < process.ProcessStartedAtUtc.AddMinutes(-2) ||
            updated < process.ProcessCompletedAtUtc.AddMinutes(-2) || updated > process.ProcessCompletedAtUtc.AddMinutes(2))
            throw new InvalidDataException("GuestPrep output is stale or belongs to a different execution phase.");
        var stages = root.GetProperty("Stages");
        if (stages.ValueKind != JsonValueKind.Array || stages.GetArrayLength() > expectedStages.Length ||
            (success && stages.GetArrayLength() != expectedStages.Length))
            throw new InvalidDataException("GuestPrep output lacks the requested initial stages.");
        var result = new List<Stage>();
        foreach (var stage in stages.EnumerateArray())
        {
            Unique(stage);
            if (stage.GetProperty("Name").GetString() != expectedStages[result.Count] ||
                !stage.GetProperty("ExitCode").TryGetInt32(out var exit))
                throw new InvalidDataException("GuestPrep stage output is unknown, duplicated or out of order.");
            var passed = Boolean(stage, "Success");
            if ((passed && exit != 0) || (success && !passed) || result.Any(x => !x.Success))
                throw new InvalidDataException("GuestPrep stage outcome is inconsistent.");
            result.Add(new Stage(expectedStages[result.Count], passed, exit));
        }
        if (success != (process.ExitCode == 0))
            throw new InvalidDataException("GuestPrep JSON and original process exit status disagree.");
        // Do not persist guest file paths, free-text messages or raw output.
        return new Output(success, updated, Convert.ToHexString(SHA256.HashData(bytes)), result.ToArray(),
            SelectedOperations: selected is null ? null : WindowsGuestPrepSelection.Parse(WindowsGuestPrepSelection.Canonical(selected)),
            DeferredVirtio: deferred);
    }
    private static bool Boolean(JsonElement value, string name)
    {
        var property = value.GetProperty(name);
        return property.ValueKind is JsonValueKind.True or JsonValueKind.False ? property.GetBoolean() :
            throw new InvalidDataException("GuestPrep output has an invalid boolean field.");
    }
    private static void Unique(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("GuestPrep report object required.");
        // Windows PowerShell's ConvertFrom-Json treats object field names
        // case-insensitively. Reject aliases such as Identity/identity before
        // its restore script can interpret a different disk record than the
        // server-side original signed-file readback.
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in value.EnumerateObject())
            if (!names.Add(property.Name)) throw new InvalidDataException("GuestPrep report has duplicate fields.");
    }
    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, int maximum, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength is long length && (length <= 0 || length > maximum))
            throw new InvalidDataException("GuestPrep output response exceeds its supported size.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var data = new MemoryStream();
        var buffer = new byte[4096];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
        {
            if (data.Length + read > maximum) throw new InvalidDataException("GuestPrep output exceeds bounded read.");
            data.Write(buffer, 0, read);
        }
        if (data.Length == 0) throw new InvalidDataException("GuestPrep output is empty.");
        return data.ToArray();
    }
}

