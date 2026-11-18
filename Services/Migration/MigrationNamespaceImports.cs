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

// BareProx migration types organized by physical directory.
// Globally imported to preserve unqualified references from existing workers and controllers.
// This file belongs to the BareProx application compilation (not the DB transfer tool).
global using BareProx.Services.Migration.OntapNative.Contracts;
global using BareProx.Services.Migration.OntapNative.Filesystem;
global using BareProx.Services.Migration.OntapNative.Guards;
global using BareProx.Services.Migration.OntapNative.Queue;
global using BareProx.Services.Migration.OntapNative.Storage;
global using BareProx.Services.Migration.Planning.Policies;
global using BareProx.Services.Migration.Planning.Scheduling;
global using BareProx.Services.Migration.Planning.Templates;
global using BareProx.Services.Migration.Database;
global using BareProx.Services.Migration.Discovery;
global using BareProx.Services.Migration.Execution;
global using BareProx.Services.Migration.Recovery;
global using BareProx.Services.Migration.Safety;
