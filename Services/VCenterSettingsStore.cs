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
using BareProx.Services;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration;

// Scoped database-backed store. Only the encrypted password is persisted.
public sealed class VCenterSettingsStore
{
    // A controller may need this settings service while migration storage
    // is fail-closed. Do not open migration storage during DI construction:
    // every actual settings read/write must still use the guarded router.
    private readonly MigrationStoreDbContext _store;
    private readonly IEncryptionService _encryption;

    public VCenterSettingsStore(MigrationStoreDbContext store, IEncryptionService encryption)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _encryption = encryption ?? throw new ArgumentNullException(nameof(encryption));
    }

    public sealed class StoredSettings
    {
        public string Server { get; init; } = "";
        public string Username { get; init; } = "";
        public string EncryptedPassword { get; init; } = "";
        public bool AllowUntrustedCertificate { get; init; }
        internal bool IsConfigured => !string.IsNullOrWhiteSpace(Server) &&
            !string.IsNullOrWhiteSpace(Username) && !string.IsNullOrWhiteSpace(EncryptedPassword);
    }

    public async Task<StoredSettings> ReadAsync(CancellationToken ct = default)
    {
        var db = _store.Db;
        var s = await db.Set<MigrationVCenterSettings>().AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == 1, ct);
        return s == null ? new StoredSettings() : new StoredSettings
        {
            Server = s.Server,
            Username = s.Username,
            EncryptedPassword = s.EncryptedPassword,
            AllowUntrustedCertificate = s.AllowUntrustedCertificate
        };
    }

    // Save operates on the same DbContext as MigrationSelection; caller commits once.
    // Neither Verify nor Save ever returns the decrypted password to the browser.
    public async Task SetAsync(string? server, string? username, string? newPassword,
        bool allowUntrusted, CancellationToken ct = default)
    {
        var db = _store.Db;
        var current = await db.Set<MigrationVCenterSettings>()
            .FirstOrDefaultAsync(x => x.Id == 1, ct);
        string targetServer = (server ?? "").Trim();
        string targetUser = (username ?? "").Trim();
        bool cleared = targetServer.Length == 0 && targetUser.Length == 0;
        if (!cleared && (targetServer.Length == 0 || targetUser.Length == 0))
            throw new InvalidOperationException("Provide both the vCenter address and username.");
        bool sameIdentity = current != null &&
            string.Equals(current.Server, targetServer, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(current.Username, targetUser, StringComparison.Ordinal);
        if (!cleared && string.IsNullOrEmpty(newPassword) &&
            (!sameIdentity || string.IsNullOrEmpty(current?.EncryptedPassword)))
            throw new InvalidOperationException("Enter the vCenter password for this server and username.");

        if (current == null)
        {
            current = new MigrationVCenterSettings { Id = 1 };
            db.Set<MigrationVCenterSettings>().Add(current);
        }
        current.Server = targetServer;
        current.Username = targetUser;
        current.AllowUntrustedCertificate = !cleared && allowUntrusted;
        current.EncryptedPassword = cleared ? "" :
            string.IsNullOrEmpty(newPassword) ? current.EncryptedPassword : _encryption.Encrypt(newPassword);
    }
}