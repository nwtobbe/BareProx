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

namespace BareProx.Models;

public sealed record HomeDashboard(
    IReadOnlyList<DashboardCluster> Clusters, IReadOnlyList<DashboardJob> RecentJobs,
    DashboardMigration? Migration);

public sealed record DashboardCluster(string Name, InventoryClusterStatus? Status,
    IReadOnlyList<DashboardNode> Nodes);

public sealed record DashboardNode(string Name, InventoryHostStatus? Status);

public sealed record DashboardJob(DateTime StartedAt, string? Type, string? RelatedVm,
    string? Status, string? ErrorMessage);

public sealed record DashboardMigration(bool Available, int Waiting, int InProgress, int Paused,
    int Completed, int Failed, int Canceled);
