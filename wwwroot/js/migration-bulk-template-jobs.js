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
    'use strict';
    const panel = document.getElementById('bulk-queue-jobs');
    const feedback = document.getElementById('bulk-queue-jobs-feedback');
    if (!panel || !feedback) return;
    let currentHtml;

    async function refresh() {
        try {
            if (document.hidden || panel.contains(document.activeElement)) return;
            const response = await fetch(panel.dataset.progressUrl, {
                credentials: 'same-origin', cache: 'no-store', redirect: 'error',
                signal: AbortSignal.timeout(10000)
            });
            if (!response.ok) throw new Error('Job progress unavailable');
            const html = await response.text();
            if (html !== currentHtml && !panel.contains(document.activeElement)) {
                const listScroll = panel.querySelector('.list-group')?.scrollTop ?? 0;
                panel.innerHTML = html;
                const list = panel.querySelector('.list-group');
                if (list) list.scrollTop = listScroll;
                currentHtml = html;
            }
            feedback.textContent = '';
        } catch {
            feedback.textContent = 'Could not refresh job progress. Retrying…';
        } finally {
            const active = panel.querySelector('[data-jobs-active="true"]');
            setTimeout(refresh, active ? 2000 : 10000);
        }
    }

    setTimeout(refresh, 2000);
})();
