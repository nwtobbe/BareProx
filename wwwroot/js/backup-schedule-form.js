/*
 * BareProx - Backup and Restore Automation for Proxmox using NetApp
 *
 * Copyright (C) 2025-2026 Tobias Modig
 *
 * This file is part of BareProx.
 * Licensed under the GNU Affero General Public License, version 3.
 * See <https://www.gnu.org/licenses/>.
 */
(() => {
    "use strict";
    document.addEventListener("DOMContentLoaded", () => {
        const form = document.getElementById("backupScheduleForm");
        const payload = document.getElementById("backupScheduleData");
        if (!form || !payload) return;
        const data = JSON.parse(payload.textContent);
        const byId = id => document.getElementById(id);
        const one = selector => form.querySelector(selector);
        const all = selector => Array.from(form.querySelectorAll(selector));
        const norm = value => String(value || "").trim().toLowerCase();
        const volumes = data.volumes || {};
        const vmByStorage = data.vms || {};
        const selectedByStorage = new Map();
        const initialExcluded = new Set((data.excluded || []).map(String));
        const cc = byId("ccRadio");
        const aa = byId("aaRadio");
        const io = byId("EnableIoFreeze");
        const snapshot = byId("UseProxmoxSnapshot");
        const memory = byId("WithMemory");
        const locking = byId("EnableLocking");
        const replicate = byId("ReplicateToSecondary");
        const notifications = byId("NotificationsEnabled");
        const recipientInput = byId("recipientEntry");
        const recipientHidden = byId("NotificationEmails");
        const recipientChips = byId("recipientChips");
        const storage = byId("StorageName");
        const retention = byId("RetentionCount");
        const retentionUnit = byId("RetentionUnit");
        const lockCount = byId("LockRetentionCount");
        const lockUnit = byId("LockRetentionUnit");
        const excludeList = byId("excludeList");
        const exclusionSearch = byId("exclFilter");
        let storagePreviouslyShown = "";
        let submitting = false;
        let submitAttempted = false;
        const touched = new Set();
        const scheduleName = one('input[name="Name"]');
        const hourStart = byId("StartHour");
        const hourEnd = byId("EndHour");
        const dayPicker = byId("scheduleDays");
        const dailyTime = byId("dailyTime");
        const weeklyTime = byId("weeklyTime");

        const lookup = (map, key) => Object.entries(map).find(([name]) => norm(name) === norm(key))?.[1];
        const selectedFrequency = () => one('input[name="SingleSchedule.Type"]:checked')?.value || "Daily";
        const selectedSeverity = () => one('input[name="NotificationSeverity"]:checked')?.value || "None";
        const isProxmox = () => Boolean(aa?.checked);
        const toHours = (count, unit) => Number(count || 0) * ({Hours: 1, Days: 24, Weeks: 168}[unit] || 0);
        const show = (element, yes) => {
            if (!element) return;
            element.classList.toggle("d-none", !yes);
            // Many messages are outside the input's parent div: Bootstrap's
            // sibling-only .invalid-feedback selector cannot reveal them.
            if (element.classList.contains("invalid-feedback")) element.classList.toggle("d-block", yes);
        };
        const invalid = (element, errorElement, yes) => {
            if (element) {
                element.classList.toggle("is-invalid", yes);
                if (yes) element.setAttribute("aria-invalid", "true");
                else element.removeAttribute("aria-invalid");
            }
            show(errorElement, yes);
        };
        const shouldShow = key => submitAttempted || touched.has(key);
        const markTouched = field => {
            if (!field) return;
            const id = field.id;
            if (id === "Name") touched.add("name");
            if (id === "StorageName") touched.add("storage");
            if (id === "StartHour" || id === "EndHour") touched.add("hours");
            if (id === "dailyTime" || id === "weeklyTime") touched.add(id);
            if (id === "RetentionCount" || id === "RetentionUnit") {
                touched.add("retention");
                if (locking.checked) touched.add("lock");
            }
            if (id === "LockRetentionCount" || id === "LockRetentionUnit" || id === "EnableLocking") touched.add("lock");
            if (id === "EnableIoFreeze" || id === "UseProxmoxSnapshot" ||
                id === "ccRadio" || id === "aaRadio") touched.add("proxmox");
            if (id === "recipientEntry" || id === "NotificationsEnabled") touched.add("recipients");
            if (field.name === "SingleSchedule.DaysOfWeek" || field.name === "SingleSchedule.Type") touched.add("days");
        };
        const write = (id, value) => { const element = byId(id); if (element) element.textContent = value; };

        function syncHourOptions() {
            if (!hourStart || !hourEnd) return;
            const start = Number(hourStart.value);
            const end = Number(hourEnd.value);
            // Keep the To list at/after From; when not editing From, its
            // list likewise excludes times after To.
            for (const option of hourEnd.options)
                option.disabled = Number(option.value) < start;
            // While From is focused, permit moving it forward past To:
            // the input handler below moves To along automatically.
            const editingStart = document.activeElement === hourStart;
            for (const option of hourStart.options)
                option.disabled = !editingStart && Number(option.value) > end;
        }

        function syncFrequency() {
            const frequency = selectedFrequency();
            for (const [type, id] of [["Hourly", "hourlySchedule"], ["Daily", "dailySchedule"], ["Weekly", "weeklySchedule"]]) {
                const panel = byId(id);
                const active = type === frequency;
                show(panel, active);
                panel?.querySelectorAll("input,select").forEach(field => { field.disabled = !active; });
            }
            byId("snapmirrorLabel").value = frequency.toLowerCase();
            syncHourOptions();
            // One shared weekday picker: multiple days for Hourly/Daily, one for Weekly.
            const dayInputs = all('#scheduleDays input[name="SingleSchedule.DaysOfWeek"]');
            const preserveLegacyWeek = frequency === "Weekly" && data.legacyMultiWeek &&
                dayInputs.filter(input => input.checked).length > 1;
            if (frequency === "Weekly" && !preserveLegacyWeek) {
                const selected = dayInputs.find(input => input.checked) || dayInputs[0];
                dayInputs.forEach(input => { input.checked = false; input.type = "radio"; });
                if (selected) selected.checked = true;
            } else {
                dayInputs.forEach(input => { input.type = "checkbox"; });
            }
            write("weekdaySelectorLabel", frequency === "Weekly" ? "Run once a week on" : "Run on these weekdays");
            write("weekdayHint", preserveLegacyWeek ?
                "This saved Weekly schedule has several days. Switch to Daily to keep them." :
                frequency === "Weekly" ? "Choose one day." : "Choose one or more days.");
            show(byId("legacyWeeklyNote"), preserveLegacyWeek);
            show(byId("weekdaysError"), false);
            // Match existing create-time retention defaults without rewriting existing edit values.
            if (!data.isEdit && !retention.dataset.userSelectedUnit) {
                const unit = ({Hourly: "Hours", Daily: "Days", Weekly: "Weeks"})[frequency];
                if (unit) retentionUnit.value = unit;
            }
        }

        function syncType() {
            const useProxmox = isProxmox();
            show(byId("appAwareOptions"), useProxmox);
            if (useProxmox) {
                if (io.checked && snapshot.checked) io.checked = false;
            } else {
                io.checked = false;
                snapshot.checked = false;
                memory.checked = false;
            }
            const showMemory = useProxmox && snapshot.checked;
            show(byId("proxmoxSnapshotOptions"), showMemory);
            if (!showMemory) memory.checked = false;
            all("#appAwareOptions input").forEach(input => { input.disabled = !useProxmox || (input === memory && !showMemory); });
            show(byId("section-exclusions"), useProxmox);
            if (!useProxmox) {
                // Switching an existing schedule back to crash-consistent
                // explicitly discards its old exclusion selection. Do not
                // repopulate it from edit payloads if Proxmox is selected again.
                initialExcluded.clear();
                selectedByStorage.clear();
                excludeList.querySelectorAll('input[name="ExcludedVmIds"]').forEach(input => {
                    input.checked = false;
                    input.disabled = true;
                });
            }
            syncExclusions();
        }

        function syncSource() {
            const meta = lookup(volumes, storage.value) || {};
            const canLock = Boolean(meta.SnapshotLockingEnabled);
            const canReplicate = (data.replicable || []).some(name => norm(name) === norm(storage.value));
            byId("ClusterId").value = meta.ClusterId || 0;
            byId("ControllerId").value = meta.ControllerId || 0;
            byId("SelectedNetappVolumeId").value = meta.SelectedNetappVolumeId || "";
            byId("VolumeUuid").value = meta.VolumeUuid || "";
            write("sourceCluster", meta.ClusterName || (meta.ClusterId ? "Cluster #" + meta.ClusterId : "Not mapped"));
            write("sourceController", meta.ControllerName || (meta.ControllerId ? "Controller #" + meta.ControllerId : "Not mapped"));
            write("sourceVolume", meta.VolumeName || meta.VolumeUuid || "Not resolved");
            write("sourceCapabilities", (canLock ? "Snapshot locking available" : "No snapshot locking") +
                " · " + (canReplicate ? "SnapMirror available" : "No SnapMirror relationship"));
            // Only show optional capabilities the selected volume actually has.
            // Keep the unavailable inputs disabled and unchecked so switching
            // datastores cannot accidentally submit previously enabled flags.
            show(byId("lockingToggle"), canLock);
            locking.disabled = !canLock;
            if (!canLock) locking.checked = false;
            write("lockingSupportHint", canLock ? "Volume supports snapshot locking (maximum 30 days)." : "");
            show(byId("section-replication"), canReplicate);
            replicate.disabled = !canReplicate;
            if (!canReplicate) replicate.checked = false;
            write("replicationSupportHint", canReplicate ?
                (meta.SnapMirrorTarget ? "Target: " + meta.SnapMirrorTarget : "A supported SnapMirror relationship is available.") : "");
            // Number visible sections sequentially if Replication is hidden.
            const notificationsNumber = byId("section-notifications")?.querySelector(".backup-section-number");
            const exclusionsNumber = byId("section-exclusions")?.querySelector(".backup-section-number");
            if (notificationsNumber) notificationsNumber.textContent = canReplicate ? "7" : "6";
            if (exclusionsNumber) exclusionsNumber.textContent = canReplicate ? "8" : "7";
            if (storagePreviouslyShown !== norm(storage.value)) {
                renderExcludedVms();
                storagePreviouslyShown = norm(storage.value);
            }
            syncLocking();
            syncExclusions();
            syncSecondaryRetention();
        }

        function syncLocking() {
            const canLock = !locking.disabled && locking.checked;
            show(byId("lockingRetention"), canLock);
            lockCount.disabled = !canLock;
            lockUnit.disabled = !canLock;
            if (canLock && !lockCount.value) lockCount.value = "1";
        }

        function syncSecondaryRetention() {
            const enabled = replicate.checked && !replicate.disabled;
            show(byId("secondaryRetentionDetails"), enabled);
            show(byId("summarySecondaryRetentionLabel"), enabled);
            show(byId("summarySecondaryRetention"), enabled);
            if (!enabled) return;
            const meta = lookup(volumes, storage.value) || {};
            const target = meta.SnapMirrorTarget || "Configured SnapMirror destination";
            const policy = meta.SecondaryRetentionPolicy;
            const counts = meta.SecondaryRetentionCounts || {};
            // sm_created is an internal SnapMirror bookkeeping label, not a schedule retention tier.
            const entries = Object.entries(counts)
                .filter(([label]) => label.trim().toLowerCase() !== "sm_created")
                .sort(([a], [b]) => {
                const order = ["hourly", "daily", "weekly"];
                const aIndex = order.indexOf(a.toLowerCase()), bIndex = order.indexOf(b.toLowerCase());
                return (aIndex < 0 ? 99 : aIndex) - (bIndex < 0 ? 99 : bIndex) || a.localeCompare(b);
            });
            const retained = entries.map(([label, count]) => label + ": " + count + " snapshots").join(" · ");
            write("secondaryRetentionTarget", "Destination: " + target);
            write("secondaryRetentionPolicy", policy ? "SnapMirror policy: " + policy : "SnapMirror policy not available");
            write("secondaryRetentionValues", retained || "No saved retention settings for the destination policy.");
            write("summarySecondaryRetention", (retained || "Not available") +
                (policy ? " (" + policy + ")" : ""));
        }

        function syncNotifications() {
            const on = !notifications.disabled && notifications.checked;
            show(byId("notificationsBody"), on);
            all('#notificationsBody input:not([type="hidden"])').forEach(input => { input.disabled = !on; });
            if (!on) recipientInput.value = "";
            updateRecipientHidden();
        }

        const recipients = [];
        const emailPattern = /^[^\s@,;]+@[^\s@,;]+\.[^\s@,;]+$/;
        function updateRecipientHidden() {
            recipientHidden.value = recipients.join(",");
            recipientChips.replaceChildren();
            recipients.forEach(address => {
                const chip = document.createElement("span");
                chip.className = "backup-recipient-chip";
                const label = document.createElement("span");
                label.textContent = address;
                const remove = document.createElement("button");
                remove.type = "button";
                remove.className = "btn-close";
                remove.setAttribute("aria-label", "Remove " + address);
                remove.disabled = notifications.disabled || !notifications.checked;
                remove.addEventListener("click", () => {
                    recipients.splice(recipients.indexOf(address), 1);
                    updateRecipientHidden();
                    refresh();
                });
                chip.append(label, remove);
                recipientChips.append(chip);
            });
        }
        function commitRecipient(raw) {
            const parts = String(raw || "").split(/[,;]/).map(value => value.trim()).filter(Boolean);
            for (const address of parts) {
                if (!emailPattern.test(address)) {
                    recipientInput.value = address;
                    invalid(recipientInput, byId("recipientsError"), true);
                    return false;
                }
                if (!recipients.some(item => norm(item) === norm(address))) recipients.push(address);
            }
            recipientInput.value = "";
            invalid(recipientInput, byId("recipientsError"), false);
            updateRecipientHidden();
            return true;
        }
        String(recipientHidden.value || "").split(/[,;]/).filter(Boolean).forEach(raw => {
            const address = raw.trim();
            if (emailPattern.test(address)) recipients.push(address);
            else recipientInput.value = address;
        });
        updateRecipientHidden();

        function storeExcludedVms() {
            if (!storagePreviouslyShown) return;
            const selected = new Set(all('#excludeList input[name="ExcludedVmIds"]:checked').map(input => input.value));
            selectedByStorage.set(storagePreviouslyShown, selected);
        }
        function renderExcludedVms() {
            storeExcludedVms();
            const key = norm(storage.value);
            const items = lookup(vmByStorage, storage.value) || [];
            const current = selectedByStorage.get(key) || new Set(items.filter(item =>
                item.selected || initialExcluded.has(String(item.value))).map(item => String(item.value)));
            selectedByStorage.set(key, current);
            excludeList.replaceChildren();
            const sorted = [...items].sort((a, b) => (Number(current.has(String(b.value))) - Number(current.has(String(a.value)))) ||
                String(a.text).localeCompare(String(b.text)));
            sorted.forEach((item, index) => {
                const row = document.createElement("div");
                row.className = "form-check backup-exclude-row";
                row.dataset.search = norm(String(item.text) + " " + String(item.value));
                const cb = document.createElement("input");
                cb.className = "form-check-input";
                cb.type = "checkbox";
                cb.name = "ExcludedVmIds";
                cb.id = "excludeVm" + index;
                cb.value = String(item.value || "");
                cb.checked = current.has(cb.value);
                const label = document.createElement("label");
                label.className = "form-check-label";
                label.htmlFor = cb.id;
                label.textContent = item.text || "VM " + cb.value;
                row.append(cb, label);
                excludeList.append(row);
            });
            filterExcluded();
            syncExclusions();
        }
        function filterExcluded() {
            const needle = norm(exclusionSearch.value);
            excludeList.querySelectorAll(".backup-exclude-row").forEach(row =>
                row.classList.toggle("d-none", !row.dataset.search.includes(needle)));
        }
        function syncExclusions() {
            const enabled = isProxmox();
            for (const input of all('#excludeList input, #exclFilter, #exclAll, #exclNone, #exclInvert')) input.disabled = !enabled;
            if (!enabled) excludeList.querySelectorAll('input[name="ExcludedVmIds"]').forEach(input => { input.checked = false; });
            const boxes = all('#excludeList input[name="ExcludedVmIds"]');
            const excluded = enabled ? boxes.filter(input => input.checked).length : 0;
            write("exclCount", excluded + " of " + boxes.length + " excluded");
            write("excludeHint", enabled ? "Checked VMs are skipped when applying Proxmox options. " +
                "Select all, none or invert acts on visible search results." :
                "Exclusions apply only with Proxmox options. Enable that backup type to choose VMs.");
        }
        function reorderExcluded() {
            storeExcludedVms();
            const rows = Array.from(excludeList.querySelectorAll(".backup-exclude-row"));
            rows.sort((a,b) => Number(b.querySelector("input").checked) - Number(a.querySelector("input").checked) ||
                a.dataset.search.localeCompare(b.dataset.search));
            rows.forEach(row => excludeList.append(row));
            filterExcluded();
            syncExclusions();
        }

        // Browser-independent application-zone calculation with DST validation.
        let timeFormat;
        try {
            timeFormat = new Intl.DateTimeFormat("en-GB", {
                timeZone: data.timeZone, year: "numeric", month: "2-digit", day: "2-digit",
                hour: "2-digit", minute: "2-digit", hourCycle: "h23"
            });
        } catch { timeFormat = null; }
        const wallParts = date => {
            if (!timeFormat) return null;
            const parts = {};
            timeFormat.formatToParts(date).forEach(p => { if (p.type !== "literal") parts[p.type] = Number(p.value); });
            return parts;
        };
        function instantForWall(y, m, d, h, minute) {
            const desired = Date.UTC(y, m - 1, d, h, minute);
            let candidate = new Date(desired);
            for (let i = 0; i < 4; i++) {
                const actual = wallParts(candidate);
                if (!actual) return null;
                const wall = Date.UTC(actual.year, actual.month - 1, actual.day, actual.hour, actual.minute);
                const delta = desired - wall;
                if (delta === 0) return candidate;
                candidate = new Date(candidate.getTime() + delta);
            }
            const p = wallParts(candidate);
            return p && p.year === y && p.month === m && p.day === d && p.hour === h && p.minute === minute ?
                candidate : null;
        }
        function nextRuns() {
            if (!timeFormat) return [];
            const now = new Date();
            const p = wallParts(now);
            if (!p) return [];
            const type = selectedFrequency();
            const selectedDays = new Set(all('#scheduleDays input[name="SingleSchedule.DaysOfWeek"]:checked').map(input => input.value));
            const hhmm = (type === "Weekly" ? byId("weeklyTime") : byId("dailyTime")).value;
            if (type !== "Hourly" && !/^\d{2}:\d{2}$/.test(hhmm)) return [];
            const [timeHour, timeMinute] = hhmm ? hhmm.split(":").map(Number) : [0, 0];
            const runs = [];
            for (let day = 0; day < 35 && runs.length < 3; day++) {
                const localDay = new Date(Date.UTC(p.year, p.month - 1, p.day + day, 12));
                const year = localDay.getUTCFullYear(), month = localDay.getUTCMonth() + 1, date = localDay.getUTCDate();
                const weekday = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"][localDay.getUTCDay()];
                if (!selectedDays.has(weekday)) continue;
                const hours = type === "Hourly" ?
                    Array.from({length: 24}, (_, hour) => hour).filter(hour =>
                        hour >= Number(byId("StartHour").value) && hour <= Number(byId("EndHour").value)) : [timeHour];
                for (const hour of hours) {
                    const instant = instantForWall(year, month, date, hour, type === "Hourly" ? 0 : timeMinute);
                    if (instant && instant.getTime() > now.getTime()) runs.push(instant);
                }
                runs.sort((a,b) => a - b);
                if (runs.length > 3) runs.length = 3;
            }
            return runs;
        }

        function updateSummary() {
            const type = selectedFrequency();
            const selectedDays = all('#scheduleDays input[name="SingleSchedule.DaysOfWeek"]:checked').map(input => input.value);
            const daySummary = selectedDays.length === 7 ? "every day" : selectedDays.join(", ") || "no days selected";
            const frequency = type === "Hourly" ?
                "Hourly " + String(byId("StartHour").value).padStart(2, "0") + ":00–" +
                    String(byId("EndHour").value).padStart(2, "0") + ":00 · " + daySummary :
                type === "Daily" ? "Daily at " + (byId("dailyTime").value || "—") + " · " + daySummary :
                "Weekly " + daySummary + " at " + (byId("weeklyTime").value || "—");
            const mode = isProxmox() ? (snapshot.checked ? "Proxmox VM snapshot" : io.checked ? "I/O freeze" : "Proxmox options") : "Crash-consistent";
            const paused = !byId("IsEnabled").checked;
            write("summaryStatus", paused ? "Paused" : "Active");
            write("summaryNextRunsTitle", paused ? "Next runs if resumed" : "Next runs");
            byId("summaryStatus").classList.toggle("is-paused", paused);
            write("summaryWhen", frequency + " · " + mode);
            const meta = lookup(volumes, storage.value) || {};
            write("summaryStorage", (storage.value || "Choose a datastore") +
                (meta.VolumeName ? " · NetApp " + meta.VolumeName : "") +
                (meta.ControllerName ? " (" + meta.ControllerName + ")" : ""));
            write("summaryRetention", retention.value + " " + norm(retentionUnit.value));
            write("summaryLocking", locking.checked && !locking.disabled ?
                "Locked " + lockCount.value + " " + norm(lockUnit.value) : "Not locked");
            write("summaryReplication", replicate.checked && !replicate.disabled ?
                "To " + (meta.SnapMirrorTarget || "configured secondary") : "Off");
            const boxes = all('#excludeList input[name="ExcludedVmIds"]');
            write("summaryVms", boxes.length + " VMs · " +
                (isProxmox() ? boxes.filter(box => box.checked).length : 0) + " excluded");
            const emails = notifications.checked && !notifications.disabled;
            write("summaryEmail", !emails ? "Off" : "On " + selectedSeverity() +
                (byId("NotifyOnSuccess").checked ? " and success" : "") +
                (recipients.length ? " · " + recipients.join(", ") : " · default recipients"));
            write("enabledCaption", byId("IsEnabled").checked ? "Active" : "Paused");
            syncSecondaryRetention();
            const list = byId("summaryNextRuns");
            list.replaceChildren();
            const runs = nextRuns();
            if (!runs.length) {
                const li = document.createElement("li");
                li.textContent = timeFormat ? "Choose valid schedule times" : "Time zone is not supported by this browser";
                list.append(li);
            } else {
                const formatter = new Intl.DateTimeFormat("en-GB", {timeZone: data.timeZone,
                    weekday: "short", day: "numeric", month: "short", hour: "2-digit", minute: "2-digit", hourCycle: "h23"});
                runs.forEach(run => {
                    const li = document.createElement("li");
                    li.textContent = formatter.format(run);
                    list.append(li);
                });
            }
            if (data.isEdit) {
                let summary = "No previous run recorded";
                if (data.lastRun) {
                    const instant = new Date(data.lastRun);
                    summary = Number.isNaN(instant.getTime()) ? "Last run time unavailable" :
                        new Intl.DateTimeFormat("en-GB", {timeZone: data.timeZone,
                            year: "numeric", month: "short", day: "numeric", hour: "2-digit", minute: "2-digit",
                            hourCycle: "h23"}).format(instant);
                    summary += " · " + (data.lastStatus || "Status not recorded");
                }
                write("summaryLastRun", summary);
            }
        }
        // One validation path drives live field feedback and submit-time summary.
        // Validation can be computed at load without showing untouched fields as red.
        function validate() {
            const errors = [];
            const check = (bad, field, feedback, key, message) => {
                const visible = Boolean(bad && shouldShow(key));
                invalid(field, feedback ? byId(feedback) : null, visible);
                if (bad) errors.push({message, field});
                return !bad;
            };
            const nameOkay = /^[A-Za-z0-9_-]{1,20}$/.test(scheduleName.value);
            write("nameCounter", scheduleName.value.length + "/20");
            check(!nameOkay, scheduleName, "nameError", "name", "Schedule name: use 1–20 letters, digits, underscores or hyphens.");
            check(!storage.value, storage, "storageError", "storage", "Storage: choose a datastore.");

            const frequency = selectedFrequency();
            const hourInvalid = frequency === "Hourly" &&
                (!hourStart.value || !hourEnd.value || Number(hourStart.value) > Number(hourEnd.value));
            check(hourInvalid, hourEnd, "hourRangeError", "hours", "To: end hour must not be earlier than start hour.");
            check(frequency === "Daily" && !dailyTime.checkValidity(), dailyTime, "dailyTimeError",
                "dailyTime", "At: choose a daily start time.");
            check(frequency === "Weekly" && !weeklyTime.checkValidity(), weeklyTime, "weeklyTimeError",
                "weeklyTime", "At: choose a weekly start time.");

            const chosenDays = all('#scheduleDays input[name="SingleSchedule.DaysOfWeek"]:checked');
            const invalidDays = chosenDays.length === 0 || (frequency === "Weekly" && chosenDays.length !== 1);
            const dayMessage = frequency === "Weekly" ?
                "Run once a week on: choose exactly one weekday." : "Run on these weekdays: choose at least one day.";
            write("weekdaysError", frequency === "Weekly" ? "Choose exactly one day." : "Choose at least one day.");
            check(invalidDays, dayPicker, "weekdaysError", "days", dayMessage);

            const retentionCount = Number(retention.value);
            const retentionUnitValid = ["Hours", "Days", "Weeks"].includes(retentionUnit.value);
            const badRetention = !retention.value || !Number.isInteger(retentionCount) ||
                retentionCount < 1 || retentionCount > 256 || !retentionUnitValid;
            check(badRetention, retention, "retentionError", "retention",
                "Keep backups for: enter 1–256 hours, days or weeks.");
            invalid(retentionUnit, null, badRetention && !retentionUnitValid && shouldShow("retention"));

            const locked = locking.checked && !locking.disabled;
            const requestedCount = Number(lockCount.value);
            const lockUnitValid = ["Hours", "Days", "Weeks"].includes(lockUnit.value);
            const badLock = locked && (!lockCount.value || !Number.isInteger(requestedCount) ||
                requestedCount < 1 || !lockUnitValid ||
                toHours(lockCount.value, lockUnit.value) > 720 ||
                toHours(lockCount.value, lockUnit.value) >= toHours(retention.value, retentionUnit.value));
            check(badLock, lockCount, "lockValidationError", "lock",
                "Lock for: use a duration less than retention and at most 30 days.");
            invalid(lockUnit, null, badLock && !lockUnitValid && shouldShow("lock"));

            const badProxmox = isProxmox() && !io.checked && !snapshot.checked;
            check(badProxmox, io, "appAwareError", "proxmox",
                "With Proxmox options: choose I/O freeze or a Proxmox snapshot.");
            invalid(snapshot, null, badProxmox && shouldShow("proxmox"));

            const badRecipient = notifications.checked && !notifications.disabled &&
                recipientInput.value.trim().length > 0 && !emailPattern.test(recipientInput.value.trim());
            check(badRecipient, recipientInput, "recipientsError", "recipients",
                "Recipients: enter a valid email address.");

            // Preserve native required/type checks for any controls not covered above,
            // but name the actual field instead of adding a generic summary line.
            for (const field of all("input, select, textarea")) {
                if (field.disabled || field.type === "hidden" || field.checkValidity() ||
                    errors.some(error => error.field === field)) continue;
                const label = field.labels?.[0]?.textContent?.replace(/\s*\*/g, "").trim() ||
                    field.getAttribute("aria-label") || field.name || "This field";
                errors.push({message: label + ": check this field.", field});
                if (submitAttempted || touched.has(field.id)) invalid(field, null, true);
            }
            return errors;
        }
        function refresh() {
            syncExclusions();
            updateSummary();
            const errors = validate();
            if (submitAttempted) updateValidationSummary(errors);
            return errors;
        }
        function updateValidationSummary(errors) {
            const summary = byId("scheduleValidationSummary");
            summary.replaceChildren();
            if (!errors.length) {
                show(summary, false);
                return;
            }
            const title = document.createElement("strong");
            title.textContent = "Please correct the following:";
            const list = document.createElement("ul");
            list.className = "mb-0 mt-2";
            errors.forEach(error => {
                const li = document.createElement("li");
                li.textContent = error.message;
                list.append(li);
            });
            summary.append(title, list);
            show(summary, true);
        }
        function snapshotForm() {
            return JSON.stringify(Array.from(new FormData(form).entries()).sort(([a, av],[b,bv]) =>
                a.localeCompare(b) || String(av).localeCompare(String(bv))));
        }
        syncFrequency();
        if (!data.isEdit) {
            if (!byId("dailyTime").value) byId("dailyTime").value = "02:00";
            if (!byId("weeklyTime").value) byId("weeklyTime").value = "02:00";
            if (!byId("RetentionCount").value) byId("RetentionCount").value = "14";
            if (!byId("StartHour").value || byId("StartHour").value === "0") byId("StartHour").value = "8";
            if (!byId("EndHour").value || byId("EndHour").value === "0") byId("EndHour").value = "18";
        }
        syncHourOptions();
        syncSource();
        syncType();
        syncNotifications();
        refresh();
        const saved = snapshotForm();

        // An increased From time shifts To forward before the form-level
        // validator sees an invalid interval. This works with mouse, touch
        // and keyboard, including repeated changes while From has focus.
        hourStart?.addEventListener("focus", syncHourOptions);
        hourStart?.addEventListener("blur", syncHourOptions);
        const adjustHourlyStart = () => {
            if (hourStart.value !== "" && hourEnd.value !== "" &&
                Number(hourStart.value) > Number(hourEnd.value))
                hourEnd.value = hourStart.value;
            syncHourOptions();
        };
        hourStart?.addEventListener("input", adjustHourlyStart);
        hourStart?.addEventListener("change", adjustHourlyStart);
        hourEnd?.addEventListener("input", syncHourOptions);
        hourEnd?.addEventListener("change", syncHourOptions);

        // Name validates as it is typed; other fields show feedback after
        // change or blur, not while a partially entered value is still being typed.
        form.addEventListener("input", event => {
            if (event.target === scheduleName) markTouched(event.target);
            refresh();
        });
        form.addEventListener("change", event => { markTouched(event.target); refresh(); });
        // Blur also marks a field touched for keyboard navigation (Tab without change).
        form.addEventListener("focusout", event => { markTouched(event.target); refresh(); });
        storage?.addEventListener("change", () => { syncSource(); refresh(); });
        all('input[name="SingleSchedule.Type"]').forEach(radio => radio.addEventListener("change", () => {
            syncFrequency(); refresh();
        }));
        byId("scheduleDays").addEventListener("change", () => {
            // Once a legacy Weekly schedule is narrowed to one day, restore
            // exclusive radio selection; no multi-day values are silently lost.
            if (selectedFrequency() === "Weekly") syncFrequency();
            touched.add("days");
            refresh();
        });
        retentionUnit?.addEventListener("change", () => { retention.dataset.userSelectedUnit = "true"; refresh(); });
        [cc,aa].forEach(radio => radio.addEventListener("change", () => { syncType(); refresh(); }));
        io.addEventListener("change", () => { if (io.checked) snapshot.checked = false; syncType(); refresh(); });
        snapshot.addEventListener("change", () => { if (snapshot.checked) io.checked = false; syncType(); refresh(); });
        locking.addEventListener("change", () => { syncLocking(); refresh(); });
        replicate.addEventListener("change", refresh);
        notifications.addEventListener("change", () => { syncNotifications(); refresh(); });
        excludeList.addEventListener("change", e => {
            if (e.target.matches('input[name="ExcludedVmIds"]')) { reorderExcluded(); refresh(); }
        });
        exclusionSearch.addEventListener("input", () => { filterExcluded(); refresh(); });
        const changeVisible = mode => {
            for (const cb of all('#excludeList input[name="ExcludedVmIds"]')) {
                if (cb.closest(".backup-exclude-row").classList.contains("d-none")) continue;
                cb.checked = mode === "invert" ? !cb.checked : mode === "all";
            }
            reorderExcluded(); refresh();
        };
        byId("exclAll").addEventListener("click", () => changeVisible("all"));
        byId("exclNone").addEventListener("click", () => changeVisible("none"));
        byId("exclInvert").addEventListener("click", () => changeVisible("invert"));
        recipientInput.addEventListener("keydown", event => {
            if (event.key === "Enter" || event.key === "," || event.key === ";") {
                event.preventDefault();
                commitRecipient(recipientInput.value);
                refresh();
            }
        });
        recipientInput.addEventListener("blur", () => { if (recipientInput.value.trim()) commitRecipient(recipientInput.value); refresh(); });
        form.addEventListener("submit", event => {
            submitAttempted = true;
            if (notifications.checked && !notifications.disabled && recipientInput.value.trim() &&
                emailPattern.test(recipientInput.value.trim())) commitRecipient(recipientInput.value);
            const errors = validate();
            if (errors.length) {
                event.preventDefault();
                event.stopPropagation();
                updateValidationSummary(errors);
                const first = errors[0].field;
                if (first?.focus) {
                    first.focus({preventScroll: true});
                    first.scrollIntoView({behavior: "smooth", block: "center"});
                } else summary.focus();
                return;
            }
            updateValidationSummary([]);
            if (!notifications.checked || notifications.disabled) {
                recipientHidden.value = "";
                byId("NotifyOnSuccess").checked = false;
                const none = byId("severityNone"); if (none) none.checked = true;
            }
            if (!isProxmox()) all('#excludeList input[name="ExcludedVmIds"]').forEach(input => { input.disabled = true; });
            submitting = true;
        });
        if (data.isEdit) window.addEventListener("beforeunload", event => {
            if (!submitting && snapshotForm() !== saved) {
                event.preventDefault();
                event.returnValue = "";
            }
        });
    });
})();
