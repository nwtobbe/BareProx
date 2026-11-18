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

using System.Threading.Channels;
using BareProx.Controllers;
using BareProx.Models;
using BulkTemplateTarget = BareProx.Controllers.MigrationController.BulkTemplateTarget;

namespace BareProx.Services.Migration;

public sealed class BulkTemplateQueueJobs(
    IServiceScopeFactory scopeFactory, ILogger<BulkTemplateQueueJobs> logger) : BackgroundService
{
    private const int MaxActiveJobs = 10;
    private const int MaxFinishedJobs = 50;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Batch> _batches = [];
    private readonly Channel<Work> _work = Channel.CreateBounded<Work>(
        new BoundedChannelOptions(MaxActiveJobs) { SingleReader = true });

    public sealed record Source(string VmxPath, string Uuid);
    public sealed record VmResult(string Name, string State, int? VmId = null, int? QueueId = null,
        string? Message = null)
    {
        public bool Pending => State is "Waiting" or "Adding";
    }

    public sealed record Job(Guid Id, DateTimeOffset SubmittedUtc, DateTimeOffset? FinishedUtc,
        IReadOnlyList<VmResult> Results);

    public sealed record Page(IReadOnlyList<Job> Jobs, Guid? SelectedId)
    {
        public Job? Selected => Jobs.FirstOrDefault(job => job.Id == SelectedId) ?? Jobs.FirstOrDefault();
    }

    internal sealed record Submission(Guid Id, int StatusCode = 202, string? Error = null);

    private sealed class Batch(string actor, Source[] sources, VmResult[] results)
    {
        public Guid Id { get; } = Guid.NewGuid();
        public string Actor { get; } = actor;
        public DateTimeOffset SubmittedUtc { get; } = DateTimeOffset.UtcNow;
        public DateTimeOffset? FinishedUtc { get; set; }
        public Source[] Sources { get; } = sources;
        public VmResult[] Results { get; } = results;
    }

    private sealed record Work(Batch Batch, IReadOnlyList<(BulkTemplateTarget Target, QueueItemDto Item)> Items);

    internal Submission Submit(string actor, IReadOnlyList<(BulkTemplateTarget Target, QueueItemDto Item)> items)
    {
        var sources = items.Select(entry => new Source(entry.Item.VmxPath!.Trim(),
            VerifiedGuestProof.Normalize(entry.Item.Uuid))).ToArray();
        var batch = new Batch(actor, sources,
            items.Select(entry => new VmResult(entry.Item.Name ?? "Unnamed VM", "Waiting")).ToArray());
        lock (_gate)
        {
            var pending = GetPendingSources().ToArray();
            var paths = pending.Select(source => source.VmxPath).ToHashSet(StringComparer.Ordinal);
            var uuids = pending.Select(source => source.Uuid).ToHashSet(StringComparer.Ordinal);
            if (sources.Any(source => paths.Contains(source.VmxPath) || uuids.Contains(source.Uuid)))
                return new(Guid.Empty, 409, "A selected VM is already in a queue job. Refresh the source list and select available VMs.");
            if (_batches.Values.Count(x => x.FinishedUtc is null) >= MaxActiveJobs ||
                !_work.Writer.TryWrite(new Work(batch, items)))
                return new(Guid.Empty, 503, "Migration queue jobs are busy. Try again after a job finishes.");
            _batches.Add(batch.Id, batch);
            return new(batch.Id);
        }
    }

    internal IReadOnlyList<Job> List(string actor)
    {
        lock (_gate)
            return _batches.Values.Where(x => x.Actor == actor && x.Results.Any(item => item.Pending))
                .OrderBy(x => x.Results.All(item => item.State == "Waiting"))
                .ThenBy(x => x.SubmittedUtc)
                .Select(x => new Job(x.Id, x.SubmittedUtc, x.FinishedUtc, x.Results.ToArray()))
                .ToArray();
    }

    internal IReadOnlyList<Source> PendingSources()
    {
        lock (_gate)
            return GetPendingSources().ToArray();
    }

    private IEnumerable<Source> GetPendingSources() => _batches.Values
        .Where(batch => batch.FinishedUtc is null)
        .SelectMany(batch => batch.Sources.Where((_, index) => batch.Results[index].Pending));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var work in _work.Reader.ReadAllAsync(stoppingToken))
            await AdmitBatchAsync(work, stoppingToken);
    }

    private async Task AdmitBatchAsync(Work work, CancellationToken ct)
    {
        var batch = work.Batch;
        for (var index = 0; index < work.Items.Count && !ct.IsCancellationRequested; index++)
        {
            var (target, item) = work.Items[index];
            string name;
            lock (_gate)
            {
                name = batch.Results[index].Name;
                batch.Results[index] = new(name, "Adding");
            }

            VmResult result;
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                using var admission = ActivatorUtilities.CreateInstance<MigrationController>(scope.ServiceProvider);
                result = await admission.AdmitBulkTemplateVmAsync(target, item, batch.Actor, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                result = new(name, "Unconfirmed", Message: "BareProx stopped. Check the migration queue before retrying.");
            }
            catch (Exception error)
            {
                logger.LogWarning("Migration queue job {JobId}, VM {Index}, could not confirm admission: {ErrorType}.",
                    batch.Id, index + 1, error.GetType().Name);
                result = new(name, "Unconfirmed", Message: "Check the migration queue and server logs before retrying.");
            }
            finally
            {
                item.GuestVerificationToken = null;
            }
            lock (_gate)
                batch.Results[index] = result;
        }

        lock (_gate)
        {
            for (var index = 0; index < batch.Results.Length; index++)
            {
                if (!batch.Results[index].Pending) continue;
                work.Items[index].Item.GuestVerificationToken = null;
                batch.Results[index] = new(batch.Results[index].Name, "Not processed",
                    Message: "BareProx stopped before attempting this VM.");
            }
            batch.FinishedUtc = DateTimeOffset.UtcNow;
            foreach (var expired in _batches.Values.Where(x => x.FinishedUtc is not null)
                .OrderByDescending(x => x.FinishedUtc).Skip(MaxFinishedJobs).Select(x => x.Id).ToArray())
                _batches.Remove(expired);
        }
    }
}
