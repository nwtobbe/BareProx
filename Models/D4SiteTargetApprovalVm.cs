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

using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Http;

namespace BareProx.Models;

public sealed class D4SiteTargetApprovalVm
{
    public int QueueId { get; set; }
    public string PlanDigest { get; set; } = "";
    public string TargetName { get; set; } = "";
    public int TargetVmId { get; set; }
    public int Revision { get; set; }
    [Required]
    public IFormFile? PolicyFile { get; set; }
    public bool TargetsReviewed { get; set; }
}
