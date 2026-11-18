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

using BareProx.Data;
using BareProx.Models;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration;

internal static class MigrationDiskVerificationSettings
{
    public static async Task<int?> ReadAsync(DbContext db, int clusterId, CancellationToken ct)
    {
        if (db is not MigrationDbContext)
            return null;

        var setting = await db.Set<MigrationDiskVerificationPreference>().AsNoTracking()
            .Where(preference => preference.ClusterId == clusterId)
            .Select(preference => new { preference.Percent, preference.PercentHundredths })
            .SingleOrDefaultAsync(ct).ConfigureAwait(false);
        if (setting is null)
            return null;
        if (setting.Percent is < 0 or > 100 ||
            setting.PercentHundredths is < 0 or > MigrationDiskVerificationPreference.MaxHundredths)
            throw new InvalidDataException("Saved disk verification percentage is outside its valid range.");

        return Math.Min(setting.PercentHundredths ?? setting.Percent * 100,
            MigrationDiskVerificationPreference.MaxSelectableHundredths);
    }
}
