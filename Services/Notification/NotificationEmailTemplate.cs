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

using System.Net;
using System.Text;

namespace BareProx.Services.Notifications;

internal sealed record NotificationEmailContent(string Html, string PlainText);

/// <summary>
/// Shared email-safe layout for backup outcomes and system alerts. All dynamic
/// content is HTML encoded; no scripts, web fonts or external image requests.
/// </summary>
internal static class NotificationEmailTemplate
{
    public static NotificationEmailContent Build(
        string category,
        string title,
        string status,
        string summary,
        IReadOnlyList<(string Label, string Value)> details,
        string? notes = null,
        IReadOnlyList<(string Label, string Value)>? metrics = null)
    {
        var (accent, tint) = status.ToLowerInvariant() switch
        {
            "success" or "recovery" or "recovered" => ("#087467", "#e9f7f3"),
            "warning" => ("#965900", "#fff3db"),
            "error" or "critical" => ("#b42318", "#fef0ed"),
            _ => ("#175cd3", "#eff5ff")
        };

        static string E(string? value) => WebUtility.HtmlEncode(value ?? "");
        static string WithBreaks(string value) => E(value.Replace("\r\n", "\n").Replace('\r', '\n'))
            .Replace("\n", "<br />", StringComparison.Ordinal);

        var html = new StringBuilder(4096);
        html.Append("<!doctype html><html lang='en'><head><meta charset='utf-8' />")
            .Append("<meta name='viewport' content='width=device-width,initial-scale=1' /></head>")
            .Append("<body style='margin:0;padding:0;background:#edf1f5;color:#1d2939;font-family:Segoe UI,Arial,Helvetica,sans-serif;'>")
            .Append("<table role='presentation' cellpadding='0' cellspacing='0' border='0' width='100%' style='background:#edf1f5;'>")
            .Append("<tr><td align='center' style='padding:28px 14px;'>")
            .Append("<table role='presentation' cellpadding='0' cellspacing='0' border='0' width='100%' ")
            .Append("style='max-width:620px;background:#ffffff;border:1px solid #dce3eb;border-radius:12px;'>")
            .Append("<tr><td style='background:#13293d;padding:22px 28px;border-radius:12px 12px 0 0;'>")
            .Append("<span style='font-size:21px;font-weight:700;letter-spacing:.2px;color:#ffffff;'>BareProx</span>")
            .Append("<span style='display:block;color:#c5d7e6;font-size:11px;letter-spacing:1.1px;margin-top:5px;'>")
            .Append(E(category.ToUpperInvariant())).Append("</span></td></tr>")
            .Append("<tr><td style='padding:28px 28px 8px;'>")
            .Append("<span style='display:inline-block;padding:6px 12px;border-radius:16px;font-weight:700;font-size:12px;")
            .Append("background:").Append(tint).Append(";color:").Append(accent).Append(";'>")
            .Append(E(status.ToUpperInvariant())).Append("</span>")
            .Append("<h1 style='margin:18px 0 8px;color:#172b4d;font-size:24px;line-height:1.3;font-weight:700;'>")
            .Append(E(title)).Append("</h1>")
            .Append("<p style='font-size:14px;line-height:1.6;color:#526477;margin:0 0 16px;'>")
            .Append(E(summary)).Append("</p></td></tr>");

        if (metrics is { Count: > 0 })
        {
            html.Append("<tr><td style='padding:8px 28px 16px;'>")
                .Append("<table role='presentation' width='100%' cellpadding='0' cellspacing='0' border='0'><tr>");
            foreach (var (label, value) in metrics)
            {
                html.Append("<td valign='top' align='center' style='width:")
                    .Append(100 / metrics.Count).Append("%;padding:13px 4px;background:#f5f7fa;border:1px solid #e1e8ef;'>")
                    .Append("<div style='color:#20364d;font-size:21px;font-weight:700;'>")
                    .Append(E(value)).Append("</div>")
                    .Append("<div style='margin-top:5px;color:#5a6b7e;font-size:11px;'>")
                    .Append(E(label)).Append("</div></td>");
            }
            html.Append("</tr></table></td></tr>");
        }

        html.Append("<tr><td style='padding:2px 28px 20px;'>")
            .Append("<table role='presentation' width='100%' cellpadding='0' cellspacing='0' border='0' ")
            .Append("style='border-top:1px solid #e4eaf0;'>");
        foreach (var (label, value) in details)
        {
            html.Append("<tr><td valign='top' style='width:36%;padding:11px 10px 11px 0;")
                .Append("border-bottom:1px solid #edf1f5;color:#68788a;font-size:13px;'>")
                .Append(E(label)).Append("</td>")
                .Append("<td valign='top' style='padding:11px 0;border-bottom:1px solid #edf1f5;")
                .Append("color:#24384c;font-weight:600;font-size:13px;overflow-wrap:anywhere;word-break:break-word;'>")
                .Append(E(value)).Append("</td></tr>");
        }
        html.Append("</table></td></tr>");

        if (!string.IsNullOrWhiteSpace(notes))
        {
            html.Append("<tr><td style='padding:0 28px 24px;'>")
                .Append("<table role='presentation' width='100%' cellpadding='0' cellspacing='0' border='0'>")
                .Append("<tr><td style='background:#f6f8fb;border-left:4px solid ")
                .Append(accent).Append(";padding:14px 16px;'>")
                .Append("<div style='font-size:12px;color:#526477;font-weight:700;margin-bottom:7px;'>DETAILS</div>")
                .Append("<div style='font-size:13px;line-height:1.55;color:#24384c;overflow-wrap:anywhere;word-break:break-word;'>")
                .Append(WithBreaks(notes)).Append("</div></td></tr></table></td></tr>");
        }

        html.Append("<tr><td style='border-top:1px solid #e4eaf0;padding:18px 28px 22px;'>")
            .Append("<p style='margin:0;color:#66788a;font-size:12px;line-height:1.5;'>")
            .Append("Automated notification from BareProx. Manage notification preferences in BareProx Settings.")
            .Append("</p></td></tr></table></td></tr></table></body></html>");

        var plain = new StringBuilder();
        plain.Append("BAREPROX  |  ").Append(category.ToUpperInvariant()).Append("  |  ")
            .Append(status.ToUpperInvariant()).AppendLine().AppendLine()
            .AppendLine(title).AppendLine()
            .AppendLine(summary).AppendLine();

        if (metrics is { Count: > 0 })
        {
            foreach (var (label, value) in metrics)
                plain.Append(label).Append(": ").AppendLine(value);
            plain.AppendLine();
        }
        foreach (var (label, value) in details)
            plain.Append(label).Append(": ").AppendLine(value);

        if (!string.IsNullOrWhiteSpace(notes))
            plain.AppendLine().AppendLine("DETAILS").AppendLine(notes);

        plain.AppendLine().AppendLine("--")
            .Append("Automated notification from BareProx.");
        return new NotificationEmailContent(html.ToString(), plain.ToString());
    }
}
