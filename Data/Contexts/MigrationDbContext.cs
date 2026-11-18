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

// BareProx — dedicated migration database foundation.

using BareProx.Models;
using BareProx.Services.Logging;
using BareProx.Services.Migration;
using Microsoft.EntityFrameworkCore;
using System.Linq;

namespace BareProx.Data
{
    // Not yet registered or migrated. Data transfer and dependency checks must
    // complete before migration services switch away from ApplicationDbContext.
    public sealed class MigrationDbContext : DbContext
    {
        public MigrationDbContext(DbContextOptions<MigrationDbContext> options) : base(options) { }

        public DbSet<MigrationSelection> MigrationSelections => Set<MigrationSelection>();
        public DbSet<MigrationDiskVerificationPreference> MigrationDiskVerificationPreferences =>
            Set<MigrationDiskVerificationPreference>();
        public DbSet<MigrationVmIdPreference> MigrationVmIdPreferences => Set<MigrationVmIdPreference>();
        public DbSet<MigrationQueueItem> MigrationQueueItems => Set<MigrationQueueItem>();
        public DbSet<MigrationRunLease> MigrationRunLeases => Set<MigrationRunLease>();
        public DbSet<MigrationNativeAttemptLease> MigrationNativeAttemptLeases => Set<MigrationNativeAttemptLease>();
        public DbSet<MigrationNativeCutoverLease> MigrationNativeCutoverLeases => Set<MigrationNativeCutoverLease>();
        public DbSet<MigrationNativeExecutionLease> MigrationNativeExecutionLeases => Set<MigrationNativeExecutionLease>();
        public DbSet<MigrationQueueLog> MigrationQueueLogs => Set<MigrationQueueLog>();
        public DbSet<MigrationVCenterSettings> MigrationVCenterSettings => Set<MigrationVCenterSettings>();
        public DbSet<MigrationTemplateRevision> MigrationTemplateRevisions => Set<MigrationTemplateRevision>();

        // Preserve existing migration-log server names when the migration writer
        // is moved from ApplicationDbContext. Reports must survive queue clearing.
        private async System.Threading.Tasks.Task StampNewLogNamesAsync(
            System.Threading.CancellationToken cancellationToken)
        {
            var pending = ChangeTracker.Entries<MigrationQueueLog>()
                .Where(e => e.State == EntityState.Added && string.IsNullOrWhiteSpace(e.Entity.ServerName))
                .Select(e => e.Entity).ToList();
            if (pending.Count == 0) return;

            var ids = pending.Select(log => log.ItemId).Distinct().ToArray();
            var names = ChangeTracker.Entries<MigrationQueueItem>()
                .Where(e => e.State != EntityState.Deleted && ids.Contains(e.Entity.Id))
                .Where(e => !string.IsNullOrWhiteSpace(e.Entity.Name))
                .ToDictionary(e => e.Entity.Id, e => e.Entity.Name!);

            var stored = await MigrationQueueItems.AsNoTracking()
                .Where(item => ids.Contains(item.Id))
                .Select(item => new { item.Id, item.Name })
                .ToListAsync(cancellationToken);
            foreach (var item in stored)
                if (!names.ContainsKey(item.Id) && !string.IsNullOrWhiteSpace(item.Name))
                    names[item.Id] = item.Name;

            foreach (var log in pending)
                if (names.TryGetValue(log.ItemId, out var serverName))
                    log.ServerName = serverName;
        }

        private void StampNewLogNames()
        {
            var pending = ChangeTracker.Entries<MigrationQueueLog>()
                .Where(e => e.State == EntityState.Added && string.IsNullOrWhiteSpace(e.Entity.ServerName))
                .Select(e => e.Entity).ToList();
            if (pending.Count == 0) return;

            var ids = pending.Select(log => log.ItemId).Distinct().ToArray();
            var names = ChangeTracker.Entries<MigrationQueueItem>()
                .Where(e => e.State != EntityState.Deleted && ids.Contains(e.Entity.Id))
                .Where(e => !string.IsNullOrWhiteSpace(e.Entity.Name))
                .ToDictionary(e => e.Entity.Id, e => e.Entity.Name!);
            foreach (var item in MigrationQueueItems.AsNoTracking()
                .Where(item => ids.Contains(item.Id))
                .Select(item => new { item.Id, item.Name }).ToList())
                if (!names.ContainsKey(item.Id) && !string.IsNullOrWhiteSpace(item.Name))
                    names[item.Id] = item.Name;

            foreach (var log in pending)
                if (names.TryGetValue(log.ItemId, out var serverName))
                    log.ServerName = serverName;
        }

        public override int SaveChanges(bool acceptAllChangesOnSuccess)
        {
            RejectGuestPrepEvidenceRewrites();
            StampNewLogNames();
            var logs = MigrationSystemLog.Capture(this);
            int saved = base.SaveChanges(acceptAllChangesOnSuccess);
            MigrationSystemLog.Saved(this, logs);
            return saved;
        }

        public override async System.Threading.Tasks.Task<int> SaveChangesAsync(
            bool acceptAllChangesOnSuccess,
            System.Threading.CancellationToken cancellationToken = default)
        {
            RejectGuestPrepEvidenceRewrites();
            await StampNewLogNamesAsync(cancellationToken);
            var logs = MigrationSystemLog.Capture(this);
            int saved = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
            MigrationSystemLog.Saved(this, logs);
            return saved;
        }

        private void RejectGuestPrepEvidenceRewrites()
        {
            if (ChangeTracker.Entries().Any(e =>
                (e.State is EntityState.Modified or EntityState.Deleted) &&
                (e.Entity is MigrationGuestPrepPlanRevision or MigrationGuestPrepPlanOperation or
                    MigrationGuestPrepPlanPrecondition or MigrationGuestPrepOperationResult or
                    MigrationGuestDiscoverySection or MigrationGuestDiscoveryFact)))
                throw new InvalidOperationException("Guest Prep observations, committed revisions and result events are append-only.");
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            MigrationGuestPrepModel.Configure(modelBuilder);
            MigrationMacAddresses.Configure(modelBuilder);
            modelBuilder.Entity<MigrationDiskVerificationPreference>().ToTable(table =>
            {
                table.HasCheckConstraint("CK_MigrationDiskVerificationPreferences_Percent",
                    "\"Percent\" BETWEEN 0 AND 100");
                table.HasCheckConstraint("CK_MigrationDiskVerificationPreferences_PercentHundredths",
                    "\"PercentHundredths\" BETWEEN 0 AND 1000");
            });
            modelBuilder.Entity<MigrationNativeAttemptLease>(entity =>
            {
                entity.HasKey(x => x.QueueItemId);
                entity.HasIndex(x => x.SourceBiosUuid).IsUnique();
                entity.HasIndex(x => x.SourceVmxPath).IsUnique();
                entity.HasIndex(x => x.TargetVmId).IsUnique();
            });
            modelBuilder.Entity<MigrationNativeExecutionLease>(entity =>
            {
                entity.HasKey(x => x.QueueItemId);
                entity.HasIndex(x => x.AttemptToken).IsUnique();
                entity.HasIndex(x => x.RunLeaseToken);
            });
            modelBuilder.Entity<MigrationNativeCutoverLease>(entity =>
            {
                entity.HasKey(x => x.QueueItemId);
                entity.HasIndex(x => x.AttemptToken).IsUnique();
                entity.HasIndex(x => x.ClusterId);
            });
            modelBuilder.Entity<MigrationTemplateRevision>(entity =>
            {
                entity.HasKey(x => new { x.TemplateId, x.Version });
                entity.Property(x => x.PlanJson).HasMaxLength(65536).IsRequired();
            });
            modelBuilder.Entity<MigrationQueueLog>()
                .Property(x => x.ServerName).HasMaxLength(200);
            modelBuilder.Entity<MigrationVCenterSettings>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.Property(x => x.Server).HasMaxLength(512).IsRequired();
                entity.Property(x => x.Username).HasMaxLength(512).IsRequired();
                entity.Property(x => x.EncryptedPassword).IsRequired();
            });
        }
    }
}
