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

using BareProx.Models;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Data;

internal static class MigrationGuestPrepModel
{
    internal static void Configure(ModelBuilder model)
    {
        model.Entity<MigrationGuestPrepFeatureVersion>(e =>
        {
            e.ToTable("MigrationGuestPrepFeatureVersions");
            e.HasKey(x => x.Name);
        });
        model.Entity<MigrationGuestVerificationSession>(e =>
        {
            e.ToTable("MigrationGuestVerificationSessions");
            e.HasKey(x => x.ProofHash);
            e.HasIndex(x => x.ExpiresUtc);
        });
        model.Entity<MigrationGuestDiscoveryRun>(e =>
        {
            e.ToTable("MigrationGuestDiscoveryRuns");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.SessionHash).IsUnique();
            e.HasOne<MigrationGuestVerificationSession>().WithMany().HasForeignKey(x => x.SessionHash)
                .OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<MigrationGuestDiscoverySection>(e =>
        {
            e.ToTable("MigrationGuestDiscoverySections");
            e.HasKey(x => new { x.RunId, x.SectionId });
            e.HasOne<MigrationGuestDiscoveryRun>().WithMany().HasForeignKey(x => x.RunId)
                .OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<MigrationGuestDiscoveryFact>(e =>
        {
            e.ToTable("MigrationGuestDiscoveryFacts");
            e.HasKey(x => new { x.RunId, x.SectionId, x.Ordinal });
            e.Property(x => x.Ordinal).ValueGeneratedNever();
            e.HasOne<MigrationGuestDiscoverySection>().WithMany().HasForeignKey(x => new { x.RunId, x.SectionId })
                .OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<MigrationGuestPrepPlanRevision>(e =>
        {
            e.ToTable("MigrationGuestPrepPlanRevisions");
            e.HasKey(x => new { x.QueueItemId, x.Revision });
            e.Property(x => x.QueueItemId).ValueGeneratedNever();
            e.Property(x => x.Revision).ValueGeneratedNever();
            e.HasOne<MigrationGuestDiscoveryRun>().WithMany().HasForeignKey(x => x.DiscoveryRunId)
                .OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<MigrationGuestPrepPlanOperation>(e =>
        {
            e.ToTable("MigrationGuestPrepPlanOperations");
            e.HasKey(x => new { x.QueueItemId, x.Revision, x.Operation });
            e.Property(x => x.QueueItemId).ValueGeneratedNever();
            e.Property(x => x.Revision).ValueGeneratedNever();
            e.HasOne<MigrationGuestPrepPlanRevision>().WithMany().HasForeignKey(x => new { x.QueueItemId, x.Revision })
                .OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<MigrationGuestPrepPlanPrecondition>(e =>
        {
            e.ToTable("MigrationGuestPrepPlanPreconditions");
            e.HasKey(x => new { x.QueueItemId, x.Revision, x.Operation, x.Ordinal });
            e.Property(x => x.QueueItemId).ValueGeneratedNever();
            e.Property(x => x.Revision).ValueGeneratedNever();
            e.Property(x => x.Ordinal).ValueGeneratedNever();
            e.HasOne<MigrationGuestPrepPlanOperation>().WithMany().HasForeignKey(x => new { x.QueueItemId, x.Revision, x.Operation })
                .OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<MigrationGuestPrepPlanHead>(e =>
        {
            e.ToTable("MigrationGuestPrepPlanHeads");
            e.HasKey(x => x.QueueItemId);
            e.Property(x => x.QueueItemId).ValueGeneratedNever();
            e.HasOne<MigrationGuestPrepPlanRevision>().WithMany().HasForeignKey(x => new { x.QueueItemId, x.Revision })
                .OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.QueueItemId, x.Revision });
        });
        model.Entity<MigrationGuestPrepOperationResult>(e =>
        {
            e.ToTable("MigrationGuestPrepOperationResults");
            e.HasKey(x => new { x.QueueItemId, x.Revision, x.Operation, x.AttemptToken, x.Sequence });
            e.Property(x => x.QueueItemId).ValueGeneratedNever();
            e.Property(x => x.Revision).ValueGeneratedNever();
            e.Property(x => x.Sequence).ValueGeneratedNever();
            e.HasOne<MigrationGuestPrepPlanOperation>().WithMany().HasForeignKey(x => new { x.QueueItemId, x.Revision, x.Operation })
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
