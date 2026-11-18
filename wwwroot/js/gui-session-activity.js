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
    const form = document.getElementById('gui-session-activity');
    const token = form?.querySelector('input[name="__RequestVerificationToken"]')?.value;
    if (!form || !token) return;

    const activityInterval = 15000;
    let nextActivity = 0;
    let timer;
    let trailingActivity;
    let checking = false;
    let recordingActivity = false;
    let ended = false;
    let pendingActivity = false;

    async function check(recordActivity = false) {
        if (ended) return;
        if (checking) {
            pendingActivity ||= recordActivity && !recordingActivity;
            return;
        }
        checking = true;
        recordingActivity = recordActivity;
        try {
            const response = await fetch(form.action, {
                method: recordActivity ? 'POST' : 'GET',
                cache: 'no-store',
                credentials: 'same-origin',
                redirect: 'manual',
                signal: AbortSignal.timeout(10000),
                headers: {
                    'X-Requested-With': 'XMLHttpRequest',
                    'X-BareProx-Gui-Session': form.dataset.session,
                    'RequestVerificationToken': token
                }
            });
            if (response.status === 409) {
                ended = true;
                window.location.reload();
                return;
            }
            if (response.status === 401 || response.type === 'opaqueredirect') {
                ended = true;
                window.location.replace(form.dataset.loginUrl);
                return;
            }
            if (!response.ok) throw new Error('Session activity could not be checked.');
            const { remainingMs } = await response.json();
            if (!Number.isFinite(remainingMs)) throw new Error('Invalid session deadline.');
            schedule(Math.max(250, remainingMs));
        } catch {
            schedule(activityInterval);
        } finally {
            checking = false;
            if (pendingActivity) {
                pendingActivity = false;
                void check(true);
            }
        }
    }

    function schedule(delay) {
        if (ended) return;
        clearTimeout(timer);
        timer = setTimeout(() => void check(), delay);
    }

    function recordInteraction() {
        clearTimeout(trailingActivity);
        trailingActivity = undefined;
        nextActivity = Date.now() + activityInterval;
        void check(true);
    }

    function onInteraction(event) {
        if (ended || !event.isTrusted || document.hidden) return;
        const delay = nextActivity - Date.now();
        if (delay <= 0) recordInteraction();
        else if (trailingActivity === undefined)
            trailingActivity = setTimeout(recordInteraction, delay);
    }

    for (const event of ['click', 'pointerdown', 'pointermove', 'keydown', 'wheel', 'touchmove']) {
        document.addEventListener(event, onInteraction, { capture: true, passive: true });
    }
    document.addEventListener('visibilitychange', () => {
        if (!document.hidden) void check();
    });
    window.addEventListener('pageshow', () => void check());
    void check();
})();
