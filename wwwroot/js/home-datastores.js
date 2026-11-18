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

(() => {
    const section = document.getElementById('datastoreUsage');
    const dashboard = section.closest('.home-dashboard');
    const tbody = document.getElementById('datastoreUsageBody');
    const updated = document.getElementById('datastoreUsageTime');
    const warning = document.getElementById('datastoreUsageWarning');
    const history = document.getElementById('datastoreHistory');
    const title = document.getElementById('datastoreHistoryTitle');
    const period = document.getElementById('datastorePeriod');
    const status = document.getElementById('datastoreHistoryStatus');
    const content = document.getElementById('datastoreChartContent');
    const chart = document.getElementById('datastoreChart');
    const historyData = document.getElementById('datastoreHistoryData');
    const capacityWarning = Number(section.dataset.capacityWarning);
    const units = ['B', 'KiB', 'MiB', 'GiB', 'TiB', 'PiB'];
    let selected = null;
    let latestUsage = [];
    let points = [];
    let historyRequest;
    let refreshing = false;

    function formatter(options, utc = false) {
        try {
            return new Intl.DateTimeFormat('sv-SE', {
                ...options, timeZone: utc ? 'UTC' : section.dataset.timeZone
            });
        } catch {
            return new Intl.DateTimeFormat('sv-SE', options);
        }
    }

    const clock = formatter({ hour: '2-digit', minute: '2-digit', second: '2-digit', hourCycle: 'h23' });
    const sampleTime = formatter({
        year: 'numeric', month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit', hourCycle: 'h23'
    });

    function bytes(value) {
        if (!Number.isFinite(value) || value < 0) return '—';
        const index = value >= 1 ? Math.min(units.length - 1, Math.floor(Math.log2(value) / 10)) : 0;
        const scaled = value / (1024 ** index);
        return scaled.toFixed(index === 0 ? 0 : scaled < 10 ? 2 : 1) + ' ' + units[index];
    }

    function sameStorage(a, b) {
        return a && b && a.clusterId === b.clusterId && a.storage === b.storage;
    }

    function addCell(row, content, css = '') {
        const cell = row.insertCell();
        cell.className = css;
        if (typeof content === 'string') cell.textContent = content;
        else cell.append(content);
        return cell;
    }

    function renderUsage() {
        const focused = document.activeElement?.closest('[data-datastore-history]');
        const focusedStorage = focused && focused.closest('tbody') === tbody ? focused.storage : null;
        tbody.replaceChildren();
        if (latestUsage.length === 0) {
            const empty = addCell(tbody.insertRow(), 'No shared NFS datastores reported.', 'text-muted text-center py-3');
            empty.colSpan = 5;
            return;
        }

        for (const storage of latestUsage) {
            const row = tbody.insertRow();
            const button = document.createElement('button');
            button.className = 'btn btn-link dashboard-datastore-link py-0 ps-0 text-start fw-semibold';
            button.type = 'button';
            button.textContent = storage.storage;
            button.title = 'View usage history';
            button.setAttribute('aria-controls', 'datastoreHistory');
            button.setAttribute('aria-expanded', String(!!sameStorage(storage, selected)));
            button.dataset.datastoreHistory = 'true';
            button.storage = storage;
            button.addEventListener('click', () => {
                selected = storage;
                history.hidden = false;
                title.textContent = storage.cluster + ' / ' + storage.storage;
                for (const item of tbody.querySelectorAll('[data-datastore-history]')) {
                    item.setAttribute('aria-expanded', String(item === button));
                }
                title.focus();
                void loadHistory();
            });
            addCell(row, button);
            const { usedBytes: used, totalBytes: total } = storage;
            if (Number.isFinite(used) && Number.isFinite(total) && total > 0) {
                const percent = used / total * 100;
                const barValue = Math.min(percent, 100);
                const progress = document.createElement('div');
                progress.className = 'progress';
                progress.setAttribute('role', 'progressbar');
                progress.setAttribute('aria-label', storage.storage + ' used');
                progress.setAttribute('aria-valuenow', barValue.toFixed(1));
                progress.setAttribute('aria-valuemin', '0');
                progress.setAttribute('aria-valuemax', '100');
                const bar = document.createElement('div');
                bar.className = 'progress-bar';
                bar.classList.toggle('dashboard-capacity-warning', percent > capacityWarning);
                bar.style.width = barValue + '%';
                progress.append(bar);
                const label = document.createElement('small');
                label.textContent = percent.toFixed(1) + '%';
                const utilization = addCell(row, progress);
                utilization.append(label);
            } else {
                addCell(row, storage.unavailable ? 'Unavailable' : 'No live reading', 'text-muted');
            }
            addCell(row, bytes(used), 'text-end text-nowrap');
            addCell(row, bytes(total), 'text-end text-nowrap');
            addCell(row, total > 0 && used !== null ? bytes(Math.max(0, total - used)) : '—', 'text-end text-nowrap');
            if (sameStorage(storage, focusedStorage)) button.focus({ preventScroll: true });
        }
    }

    async function readJson(url, signal) {
        const response = await fetch(url, { cache: 'no-store', credentials: 'same-origin', signal });
        if (!response.ok || !(response.headers.get('content-type') || '').includes('json'))
            throw new Error('Data unavailable');
        return response.json();
    }

    async function refreshUsage() {
        if (refreshing || document.hidden) return;
        refreshing = true;
        try {
            const data = await readJson(section.dataset.usageUrl);
            latestUsage = data.storages;
            renderUsage();
            const sampled = data.sampledAtUtc ? new Date(data.sampledAtUtc) : null;
            updated.textContent = sampled && !Number.isNaN(sampled.getTime())
                ? 'Sampled ' + sampleTime.format(sampled)
                : 'Waiting for background datastore sample';
            warning.textContent = data.warnings.join('; ');
            warning.classList.toggle('d-none', data.warnings.length === 0);
        } catch {
            updated.textContent = 'Unable to refresh datastore usage';
            warning.textContent = 'Live Proxmox storage information is unavailable.';
            warning.classList.remove('d-none');
        } finally {
            refreshing = false;
        }
    }

    async function loadHistory() {
        historyRequest?.abort();
        const request = new AbortController();
        historyRequest = request;
        const url = new URL(section.dataset.historyUrl, document.baseURI);
        url.search = new URLSearchParams({
            clusterId: selected.clusterId, storage: selected.storage, period: period.value
        });
        content.hidden = true;
        status.textContent = 'Loading datastore history…';
        try {
            const data = await readJson(url, request.signal);
            if (request.signal.aborted) return;
            points = data;
            if (points.length === 0) {
                status.textContent = 'No samples yet for this period. BareProx collects usage hourly.';
                return;
            }
            historyData.replaceChildren();
            for (const point of points) {
                const row = historyData.insertRow();
                addCell(row, sampleTime.format(new Date(point.measuredAt * 1000)));
                addCell(row, bytes(point.usedBytes));
                addCell(row, bytes(point.totalBytes));
            }
            const latest = points.at(-1);
            const change = latest.usedBytes - points[0].usedBytes;
            const delta = change === 0 ? 'No change in used space'
                : 'Used space ' + (change > 0 ? 'grew by ' : 'shrunk by ') + bytes(Math.abs(change));
            status.textContent = points.length === 1
                ? 'One sample recorded at ' + sampleTime.format(new Date(latest.measuredAt * 1000)) + '.'
                : delta + ' from the first to the latest sample.';
            content.hidden = false;
            drawChart();
        } catch {
            if (!request.signal.aborted) status.textContent = 'Datastore history could not be loaded.';
        }
    }

    function drawChart() {
        if (history.hidden || content.hidden || points.length === 0) return;
        const context = chart.getContext('2d');
        if (!context) return;
        const width = chart.clientWidth;
        const height = chart.clientHeight;
        if (width < 110 || height < 100) return;
        const ratio = window.devicePixelRatio || 1;
        chart.width = Math.round(width * ratio);
        chart.height = Math.round(height * ratio);
        context.scale(ratio, ratio);
        context.font = '12px system-ui, sans-serif';
        const theme = getComputedStyle(dashboard);
        const grid = theme.getPropertyValue('--app-line').trim() || '#8d96a4';
        const ink = theme.getPropertyValue('--app-ink').trim() || theme.color;
        const left = 72, right = width - 12, top = 14, bottom = height - 30;
        const max = Math.max(...points.map(p => Math.max(p.totalBytes, p.usedBytes)));
        const first = points[0].bucketStart;
        const distance = points.at(-1).bucketStart - first;
        const x = point => distance ? left + (point.bucketStart - first) / distance * (right - left) : (left + right) / 2;
        const y = value => bottom - value / max * (bottom - top);
        context.strokeStyle = grid;
        context.fillStyle = ink;
        context.textAlign = 'right';
        context.textBaseline = 'middle';
        for (let index = 0; index <= 4; index++) {
            const value = max * index / 4;
            context.beginPath();
            context.moveTo(left, y(value));
            context.lineTo(right, y(value));
            context.stroke();
            context.fillText(bytes(value), left - 7, y(value));
        }

        function consecutive(previous, next) {
            const unitsInSeconds = { hour: 3600, day: 86400, week: 604800 };
            const step = unitsInSeconds[period.value];
            if (step) return next.bucketStart - previous.bucketStart === step;
            const expected = new Date(previous.bucketStart * 1000);
            expected.setUTCMonth(expected.getUTCMonth() + (period.value === 'year' ? 12 : 1));
            return expected.getTime() === next.bucketStart * 1000;
        }

        for (const [field, color, dash] of [
            ['totalBytes', '--dashboard-total', [5, 4]], ['usedBytes', '--dashboard-used', []]
        ]) {
            context.strokeStyle = theme.getPropertyValue(color).trim();
            context.fillStyle = context.strokeStyle;
            context.lineWidth = field === 'usedBytes' ? 2.5 : 1.5;
            context.setLineDash(dash);
            context.beginPath();
            points.forEach((point, index) => {
                if (index > 0 && consecutive(points[index - 1], point))
                    context.lineTo(x(point), y(point[field]));
                else
                    context.moveTo(x(point), y(point[field]));
            });
            context.stroke();
            points.forEach((point, index) => {
                if ((index === 0 || !consecutive(points[index - 1], point)) &&
                    (index === points.length - 1 || !consecutive(point, points[index + 1]))) {
                    context.beginPath();
                    context.arc(x(point), y(point[field]), 3, 0, 2 * Math.PI);
                    context.fill();
                }
            });
        }
        context.fillStyle = ink;
        const labels = period.value === 'year' ? formatter({ year: 'numeric' }, true)
            : period.value === 'month' ? formatter({ month: 'short', year: 'numeric' }, true)
            : period.value === 'hour' ? formatter({ month: 'short', day: 'numeric', hour: '2-digit' })
            : formatter({ month: 'short', day: 'numeric' }, true);
        const ticks = Math.min(points.length, Math.max(1, Math.floor((right - left) / 90)));
        for (let index = 0; index < ticks; index++) {
            const point = points[ticks === 1 ? 0 : Math.round(index * (points.length - 1) / (ticks - 1))];
            context.textAlign = index === 0 ? 'left' : index === ticks - 1 ? 'right' : 'center';
            context.fillText(labels.format(new Date(point.bucketStart * 1000)), x(point), bottom + 15);
        }
    }

    document.getElementById('closeDatastoreHistory').addEventListener('click', () => {
        historyRequest?.abort();
        history.hidden = true;
        const button = [...tbody.querySelectorAll('[data-datastore-history]')]
            .find(item => sameStorage(item.storage, selected));
        button?.setAttribute('aria-expanded', 'false');
        button?.focus();
        selected = null;
    });
    period.addEventListener('change', () => { if (selected) void loadHistory(); });
    if (typeof ResizeObserver === 'function') new ResizeObserver(drawChart).observe(chart);
    else window.addEventListener('resize', drawChart);
    new MutationObserver(drawChart).observe(document.documentElement, {
        attributes: true, attributeFilter: ['data-bareprox-theme']
    });
    void refreshUsage();
    setInterval(refreshUsage, 60000);
    document.addEventListener('visibilitychange', () => { if (!document.hidden) void refreshUsage(); });
})();
