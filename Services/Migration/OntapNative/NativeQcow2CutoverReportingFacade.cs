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
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Models;
using Microsoft.Extensions.Logging;
using Renci.SshNet;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Opt-in native cutover facade that persists success and failure to existing
/// BareProx queue logs. Does not change existing automated migration executor.
/// Caller must only invoke after confirmed VMware source shutdown.
/// </summary>
public sealed class NativeQcow2CutoverReportingFacade
{
    private readonly NativeQcow2CutoverService _cutover;
    private readonly NativeQcow2QueueReportService _reports;
    private readonly ILogger<NativeQcow2CutoverReportingFacade> _logger;

    public NativeQcow2CutoverReportingFacade(
        NativeQcow2CutoverService cutover,
        NativeQcow2QueueReportService reports,
        ILogger<NativeQcow2CutoverReportingFacade> logger)
    {
        _cutover = cutover ?? throw new ArgumentNullException(nameof(cutover));
        _reports = reports ?? throw new ArgumentNullException(nameof(reports));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IReadOnlyList<NativeQcow2AutomatedImportCoordinator.DiskResult>> ExecuteAsync(
        MigrationQueueItem item,
        NativeQcow2CutoverService.Options options,
        SftpClient connectedProxmoxSftp,
        SshClient connectedProxmoxSsh,
        HttpClient authenticatedOntap,
        Func<CancellationToken, Task> assertVmwarePoweredOff,
        Func<int, Stream, CancellationToken, Task> proveDiskEquivalent,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        try
        {
            var result = await _cutover.ExecuteAsync(item, options,
                connectedProxmoxSftp, connectedProxmoxSsh, authenticatedOntap,
                assertVmwarePoweredOff, proveDiskEquivalent, ct).ConfigureAwait(false);
            await _reports.RecordCompletedDisksAsync(item.Id, result, ct).ConfigureAwait(false);
            return result;
        }
        catch (Exception original)
        {
            try
            {
                await _reports.RecordFailureAsync(item.Id, "NativeCutover",
                    original, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception secondary)
            {
                _logger.LogError(secondary,
                    "Could not record native migration failure for queue {QueueId}", item.Id);
            }
            throw;
        }
    }
}
