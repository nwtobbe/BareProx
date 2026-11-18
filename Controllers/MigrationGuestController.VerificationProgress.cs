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

using BareProx.Services;
using BareProx.Services.Migration;
using BareProx.Services.Migration.OntapNative;
using BareProx.Services.Migration.Planning;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json;

namespace BareProx.Controllers;

public sealed partial class MigrationGuestController
{
    // Same authenticated, antiforgery-protected request and original verification
    // result. No polling cache, shared identifiers, secrets or raw guest output.
    private async Task<IActionResult> VerifyWithProgressAsync(VerifyRequest input,
        VCenterSettingsStore settings, IEncryptionService encryption,
        GuestVerificationStore proofs, NativeQcow2GuestOsAttestationService osAttestation,
        ILogger<MigrationGuestController> logger, bool linux, CancellationToken ct)
    {
        try
        {
            if (input?.StreamProgress != true)
                return await VerifyCore(input!, settings, encryption, proofs, osAttestation, logger, linux, ct);

            Response.ContentType = "application/x-ndjson; charset=utf-8";
            Response.Headers["Cache-Control"] = "no-store";
            Response.Headers["X-Accel-Buffering"] = "no";
            var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            string stage = "Validating the request and saved credentials";
            async Task Send(object value)
            {
                await Response.WriteAsync(JsonSerializer.Serialize(value, json) + "\n", ct);
                await Response.Body.FlushAsync(ct);
            }
            async Task Progress(string current)
            {
                stage = current switch
                {
                    "vCenter session" => "Connecting and authenticating with vCenter",
                    "vCenter VM inventory" => "Finding the source VM in vCenter",
                    "vCenter VM identity" => "Checking the source VM identity and power state",
                    "VMware Guest Operations" => "Verifying guest credentials through VMware Tools",
                    "guest verification database proof" => "Saving the verified guest credential proof",
                    _ => current
                };
                await Send(new { type = "progress", stage });
            }
            await Progress(stage);
            var result = await VerifyCore(input, settings, encryption, proofs, osAttestation, logger, linux, ct, Progress);
            if (result is ObjectResult body)
                await Send(new { type = "result", stage, status = body.StatusCode ?? 200, data = body.Value });
            else
                await Send(new { type = "result", stage, status = 403,
                    data = new { ok = false, message = "Verification request was not authorized. Reload and sign in again." } });
            return new EmptyResult();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return GuestRequestCanceled(logger, "verification");
        }
    }
}
