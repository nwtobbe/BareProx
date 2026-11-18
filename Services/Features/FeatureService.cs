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

/*
 * BareProx - Backup and Restore Automation for Proxmox using NetApp
 * Copyright (C) 2025-2026 Tobias Modig
 * Licensed under the GNU Affero General Public License v3.
 */
using System;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Controllers;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Features
{
    public sealed class FeatureService : IFeatureService
    {
        internal const string MigrationFeatureKey = "ExperimentalExtra";
        internal const string MigrationResetPendingKey = "MigrationResetPending";
        private readonly ApplicationDbContext _db;
        private readonly IMigrationQueueRunner _migrationRunner;
        private readonly MigrationStoreDbContext _migrationStore;

        public FeatureService(ApplicationDbContext db, IMigrationQueueRunner migrationRunner,
            MigrationStoreDbContext migrationStore)
        {
            _db = db;
            _migrationRunner = migrationRunner;
            _migrationStore = migrationStore;
        }

        public async Task<bool> IsEnabledAsync(string key, CancellationToken ct = default)
        {
            var row = await _db.FeatureToggles.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Key == key, ct);
            return row?.Enabled == true;
        }

        public async Task SetAsync(string key, bool enabled, CancellationToken ct = default)
        {
            if (key != MigrationFeatureKey)
            {
                await SaveToggleAsync(key, enabled, ct);
                return;
            }

            using var reset = enabled ? null : (MigrationFeatureActivity.TryBeginReset()
                ?? throw new MigrationResetBlockedException(
                    "Migration work is still active. Wait for it to finish before turning Migration off."));
            await MigrationQueueControlGate.Sync.WaitAsync(ct);
            try
            {
                if (enabled)
                {
                    if (await IsEnabledAsync(MigrationResetPendingKey, ct))
                        throw new MigrationResetBlockedException(
                            "Finish clearing migration data before enabling Migration.");
                    await SaveToggleAsync(key, true, ct);
                    return;
                }

                var migrationDb = _migrationStore.Db;
                await using var migrationTx = await migrationDb.Database.BeginTransactionAsync(
                    System.Data.IsolationLevel.Serializable, ct);
                await MigrationStoreReset.RequireIdleAsync(migrationDb, _migrationRunner, ct);
                await MigrationStoreReset.ClearAsync(migrationDb, ct);

                // The legacy store shares its transaction with the feature flag.
                // For a dedicated store, record an interrupted-reset marker
                // atomically with disabling admission in the separate MainDB.
                var dedicated = migrationDb is MigrationDbContext;
                if (dedicated)
                    await SetToggleAsync(MigrationResetPendingKey, true, ct);
                await SaveToggleAsync(key, false, ct);
                await migrationTx.CommitAsync(CancellationToken.None);
                if (dedicated)
                    await SaveToggleAsync(MigrationResetPendingKey, false, CancellationToken.None);
                MigrationAutomationQueueStageController.ResetOperatorStopAfterQueueRecovery(_migrationRunner);
            }
            finally { MigrationQueueControlGate.Sync.Release(); }
        }

        private async Task SaveToggleAsync(string key, bool enabled, CancellationToken ct)
        {
            await SetToggleAsync(key, enabled, ct);
            await _db.SaveChangesAsync(ct);
        }

        private async Task SetToggleAsync(string key, bool enabled, CancellationToken ct)
        {
            var row = await _db.FeatureToggles
                .FirstOrDefaultAsync(x => x.Key == key, ct);
            if (row is null)
                _db.FeatureToggles.Add(new FeatureToggle { Key = key, Enabled = enabled });
            else
                row.Enabled = enabled;
        }
    }
}
