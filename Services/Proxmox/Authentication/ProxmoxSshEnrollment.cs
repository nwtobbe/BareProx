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

using System;
using System.Linq;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using Microsoft.EntityFrameworkCore;
using Renci.SshNet;

namespace BareProx.Services;

// Called under the existing infrastructure/migration configuration gate.
// The current credential remains active until the replacement works on
// every configured node. The pending encrypted key is saved before any
// remote authorized_keys write, so an interrupted enrollment is retryable.
internal static class ProxmoxSshEnrollment
{
    internal static async Task<string> VerifyNodeAsync(ProxmoxHost host,
        ProxmoxSshAccess.Material material, CancellationToken ct, bool requireRoot)
    {
        using var ssh = new ProxmoxSshClient(material);
        await ConnectNodeAsync(ssh, host, ct, requireRoot);
        return ssh.ObservedFingerprint ??
            throw new InvalidOperationException("No SSH server fingerprint was received.");
    }

    private static async Task ConnectNodeAsync(ProxmoxSshClient ssh, ProxmoxHost host,
        CancellationToken ct, bool requireRoot)
    {
        ssh.ConnectionInfo.Timeout = TimeSpan.FromSeconds(15);
        await ssh.ConnectAsync(ct);
        if (string.IsNullOrWhiteSpace(host.Hostname))
            throw new InvalidOperationException("The configured Proxmox node name is required.");
        string name = Run(ssh, host.Hostname.Contains('.') ? "hostname -f" : "hostname -s", ct);
        if (!string.Equals(name, host.Hostname, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("SSH node identity does not match the configured host.");
        if (requireRoot && Run(ssh, "id -u", ct) != "0")
            throw new InvalidOperationException("SSH login is not root.");
    }

    private static string Run(SshClient ssh, string command, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var cmd = ssh.CreateCommand(command);
        cmd.CommandTimeout = TimeSpan.FromSeconds(15);
        string value = cmd.Execute().Trim();
        if (cmd.ExitStatus != 0)
            throw new InvalidOperationException("Proxmox SSH enrollment command failed.");
        ct.ThrowIfCancellationRequested();
        return value;
    }


    internal static string PreviousKeysRevision(ProxmoxCluster cluster) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            cluster.SshPreviousPublicKeys, cluster.SshKeyFingerprint, cluster.UseSshKey,
            cluster.SshPendingCredentialEnc
        }))));

    private static string KeyIdentity(string line)
    {
        var match = Regex.Match(line, @"^(?:from=""[^""\r\n]+""[ \t]+)?(?<type>ssh-rsa|ssh-ed25519|ecdsa-sha2-nistp(?:256|384|521))[ \t]+(?<blob>[A-Za-z0-9+/]+={0,2})(?:[ \t]|$)",
            RegexOptions.CultureInvariant);
        if (!match.Success)
            throw new InvalidOperationException("Invalid recorded SSH public key.");
        var blob = match.Groups["blob"].Value;
        _ = Convert.FromBase64String(blob);
        return match.Groups["type"].Value + " " + blob;
    }

    internal sealed record RevocationResult(int RemovedLines, string[] RemovedIdentities);

    // Revoke by key identity, not comment. Preserve all unrelated lines and
    // options byte-for-byte; never truncate the live shared authorization file.
    private const string RevokeScript = """
        import base64, json, os, re, sys, tempfile
        path = "/etc/pve/priv/authorized_keys"
        if os.path.realpath("/root/.ssh/authorized_keys") != path or not os.path.isfile(path):
            raise RuntimeError("shared authorization file not found")
        request = json.loads(base64.b64decode(sys.argv[1]))
        retired = set(request["retired"])
        protected = set(request["protected"])
        current = request["current"]
        token = re.compile(rb'(?:[^ \t\r\n"\\]+|\\.|"(?:[^"\\]|\\.)*")+')
        types = {b"ssh-rsa", b"ssh-ed25519", b"ecdsa-sha2-nistp256",
                 b"ecdsa-sha2-nistp384", b"ecdsa-sha2-nistp521"}
        def identity(line):
            rest = line.lstrip(b" \t")
            if not rest or rest.startswith(b"#"):
                return None
            fields = []
            for _ in range(3):
                m = token.match(rest)
                if m is None:
                    break
                fields.append(m.group())
                rest = rest[m.end():].lstrip(b" \t")
            offset = 0 if fields and fields[0] in types else 1
            if len(fields) <= offset + 1 or fields[offset] not in types:
                return None
            blob = fields[offset + 1]
            if not re.fullmatch(rb"[A-Za-z0-9+/]+={0,2}", blob):
                return None
            return (fields[offset] + b" " + blob).decode("ascii")
        with open(path, "rb") as f:
            original = f.read(4 * 1024 * 1024 + 1)
        if len(original) > 4 * 1024 * 1024:
            raise RuntimeError("authorization file too large")
        lines = original.split(b"\n")
        if not any(identity(line) == current for line in lines):
            raise RuntimeError("active key is not present in shared file")
        removed = []
        kept = []
        for line in lines:
            ident = identity(line)
            if ident in retired and ident not in protected:
                removed.append(ident)
            else:
                kept.append(line)
        if removed:
            replacement = b"\n".join(kept)
            if not any(identity(line) == current for line in kept):
                raise RuntimeError("active key would be removed")
            fd, temp = tempfile.mkstemp(prefix="bareprox-authorized-keys-", dir=os.path.dirname(path))
            try:
                with os.fdopen(fd, "wb") as out:
                    out.write(replacement)
                    out.flush()
                    os.fsync(out.fileno())
                # Detect concurrent edits before the atomic publication step.
                with open(path, "rb") as f:
                    if f.read() != original:
                        raise RuntimeError("authorization file changed concurrently")
                os.replace(temp, path)
                with open(path, "rb") as f:
                    if f.read() != replacement:
                        raise RuntimeError("authorization file readback differs")
            finally:
                if os.path.exists(temp):
                    os.unlink(temp)
        print(json.dumps({"RemovedLines": len(removed),
                          "RemovedIdentities": sorted(set(removed))}))
        """;

    internal static async Task<int> RevokePreviousAsync(ApplicationDbContext db, ProxmoxCluster cluster,
        IEncryptionService encryption, CancellationToken ct)
    {
        var entries = (cluster.SshPreviousPublicKeys ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (entries.Length == 0) return 0;
        if (!cluster.UseSshKey)
            throw new InvalidOperationException("Select the active SSH key before revoking previous keys.");
        if (entries.Length > 256)
            throw new InvalidOperationException("Too many previous keys for automatic revocation.");
        var current = ProxmoxSshAccess.Read(cluster, cluster.SshCredentialEnc, encryption);
        var currentIdentity = KeyIdentity(current.PublicKey);
        var protectedIds = new HashSet<string>(StringComparer.Ordinal) { currentIdentity };
        if (!string.IsNullOrWhiteSpace(cluster.SshPendingCredentialEnc))
            protectedIds.Add(KeyIdentity(ProxmoxSshAccess.Read(cluster,
                cluster.SshPendingCredentialEnc, encryption).PublicKey));
        var retired = entries.Select(KeyIdentity).Distinct(StringComparer.Ordinal)
            .Where(x => !protectedIds.Contains(x)).ToArray();
        if (retired.Length == 0) return 0;
        var seed = cluster.Hosts.OrderBy(h => h.Id).FirstOrDefault() ??
            throw new InvalidOperationException("No Proxmox host configured.");
        foreach (var host in cluster.Hosts)
            await VerifyNodeAsync(host, ProxmoxSshAccess.Create(host, cluster, encryption),
                ct, requireRoot: true);
        using var ssh = new ProxmoxSshClient(seed, cluster, encryption);
        await ConnectNodeAsync(ssh, seed, ct, requireRoot: true);
        string payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            retired, @protected = protectedIds.ToArray(), current = currentIdentity
        })));
        if (payload.Length > 96000)
            throw new InvalidOperationException("Previous key list is too large.");
        string program = Convert.ToBase64String(Encoding.UTF8.GetBytes(RevokeScript));
        string output = Run(ssh, "python3 -c \"$(printf %s '" + program +
            "' | base64 -d)\" '" + payload + "'", ct);
        var result = JsonSerializer.Deserialize<RevocationResult>(output) ??
            throw new InvalidOperationException("No revocation receipt.");
        if (result.RemovedLines < 0 || result.RemovedIdentities is null ||
            result.RemovedIdentities.Length > result.RemovedLines ||
            (result.RemovedLines == 0) != (result.RemovedIdentities.Length == 0) ||
            result.RemovedIdentities.Any(x => !retired.Contains(x, StringComparer.Ordinal)))
            throw new InvalidOperationException("Invalid revocation receipt.");
        if (result.RemovedLines == 0) return 0;

        foreach (var host in cluster.Hosts)
            await VerifyNodeAsync(host, ProxmoxSshAccess.Create(host, cluster, encryption),
                ct, requireRoot: true);
        var removed = result.RemovedIdentities.ToHashSet(StringComparer.Ordinal);
        cluster.SshPreviousPublicKeys = string.Join("\n", entries.Where(x => !removed.Contains(KeyIdentity(x))));
        await db.SaveChangesAsync(ct);
        return result.RemovedLines;
    }

    internal const string GenerationRequiresRootHint = "With a non-root API user, SSH needs a root key that is already in /etc/pve/priv/authorized_keys. Generating a key or using password SSH requires root@pam.";

    internal static bool IsRootApiLogin(string? username) =>
        string.Equals(username?.Trim(), "root@pam", StringComparison.OrdinalIgnoreCase);

    internal static bool CanGenerateKey(ProxmoxCluster cluster) =>
        IsRootApiLogin(cluster.Username) ||
        (cluster.UseSshKey && !string.IsNullOrWhiteSpace(cluster.SshCredentialEnc));

    // Caller must verify every configured host using this exact key before
    // activating it. The caller saves host pins and credential in one write.
    internal static void ActivateVerifiedKey(ProxmoxCluster cluster, ProxmoxSshAccess.Credential candidate,
        IEncryptionService encryption, bool clearPending = true)
    {
        string? oldPublic = cluster.SshPublicKey;
        if (!string.IsNullOrWhiteSpace(oldPublic) && oldPublic != candidate.PublicKey)
        {
            var oldLines = (cluster.SshPreviousPublicKeys ?? "").Split('\n',
                StringSplitOptions.RemoveEmptyEntries);
            cluster.SshPreviousPublicKeys = string.Join("\n", oldLines.Append(oldPublic).Distinct());
        }
        cluster.SshCredentialEnc = ProxmoxSshAccess.Protect(cluster, candidate, encryption);
        cluster.SshPublicKey = candidate.PublicKey;
        cluster.SshKeyFingerprint = candidate.Fingerprint;
        if (clearPending) cluster.SshPendingCredentialEnc = null;
        cluster.UseSshKey = true;
        cluster.GenerateSshKeyOnFirstHost = false;
        cluster.SshFirstHostSourceAddress = null;
    }

    internal static async Task<string> ConfigureAsync(ApplicationDbContext db, ProxmoxCluster cluster,
        IEncryptionService encryption, string mode, string? privateKey, string? passphrase,
        CancellationToken ct, string? sourceAddress = null)
    {
        // A non-root API account is not a root Linux SSH credential.
        // Reject unsupported modes before preparing or persisting any key.
        if ((mode == "generate" && !CanGenerateKey(cluster)) ||
            ((mode is "password" or "verify-password") && !IsRootApiLogin(cluster.Username)))
            return GenerationRequiresRootHint;

        var hosts = cluster.Hosts.OrderBy(h => h.Id).ToArray();
        if (hosts.Length == 0 && mode is not ("import" or "discard"))
            return "Add at least one Proxmox host before configuring SSH.";
        string stage = "preparation";
        try
        {
            if (mode is "password" or "verify-password")
            {
                var verifiedPins = new Dictionary<int, string>();
                foreach (var host in hosts)
                {
                    stage = "password verification for " + host.Hostname;
                    verifiedPins[host.Id] = await VerifyNodeAsync(host, ProxmoxSshAccess.Password(host.HostAddress,
                        ProxmoxSshAccess.PasswordUsername(cluster), encryption.Decrypt(cluster.PasswordHash),
                        host.SshHostFingerprint), ct, requireRoot: true);
                }
                foreach (var host in hosts) host.SshHostFingerprint = verifiedPins[host.Id];
                if (mode == "password")
                {
                    cluster.UseSshKey = false;
                    cluster.GenerateSshKeyOnFirstHost = false;
                    cluster.SshFirstHostSourceAddress = null;
                }
                await db.SaveChangesAsync(ct);
                return mode == "password"
                    ? "Password SSH authentication verified and selected. Existing SSH keys are retained."
                    : "Password SSH host fingerprints verified.";
            }

            if (mode == "discard")
            {
                if (string.IsNullOrEmpty(cluster.SshPendingCredentialEnc))
                    return "No pending SSH key.";
                var abandoned = ProxmoxSshAccess.Read(cluster, cluster.SshPendingCredentialEnc, encryption);
                // Its public key may already have reached the cluster. Keep
                // the exact public line for operator review; do not touch
                // remote authorized_keys or the current active key.
                var oldLines = (cluster.SshPreviousPublicKeys ?? "").Split('\n',
                    StringSplitOptions.RemoveEmptyEntries);
                cluster.SshPreviousPublicKeys = string.Join("\n", oldLines.Append(abandoned.PublicKey).Distinct());
                cluster.SshPendingCredentialEnc = null;
                cluster.GenerateSshKeyOnFirstHost = false;
                cluster.SshFirstHostSourceAddress = null;
                await db.SaveChangesAsync(ct);
                return "Pending key discarded. Review previous public keys for possible manual revocation.";
            }

            if (mode is not ("generate" or "import" or "retry" or "key"))
                return "Unknown SSH authentication method.";

            ProxmoxSshAccess.Credential candidate;
            if (mode == "key")
            {
                candidate = ProxmoxSshAccess.Read(cluster, cluster.SshCredentialEnc, encryption);
            }
            else if (mode == "retry")
            {
                candidate = ProxmoxSshAccess.Read(cluster, cluster.SshPendingCredentialEnc, encryption);
                if (candidate.Generated && !CanGenerateKey(cluster))
                    return GenerationRequiresRootHint + " Discard the pending generated key before importing a pre-authorized key.";
            }
            else
            {
                if (!string.IsNullOrEmpty(cluster.SshPendingCredentialEnc))
                    return "An SSH key is pending. Retry it before creating another key.";
                if (mode == "import" && string.IsNullOrWhiteSpace(privateKey))
                    return "Enter the existing SSH private key.";
                if (mode != "generate" && !string.IsNullOrWhiteSpace(sourceAddress))
                    return "Source restrictions are supported for newly generated keys only.";
                candidate = ProxmoxSshAccess.Prepare(mode == "import" ? privateKey : null,
                    mode == "import" ? passphrase : null, sourceAddress);
                if (string.Equals(candidate.Fingerprint, cluster.SshKeyFingerprint, StringComparison.Ordinal))
                    return "This key is already configured. Select Use saved key to verify it.";
                cluster.SshPendingCredentialEnc = ProxmoxSshAccess.Protect(cluster, candidate, encryption);
                // Durable pending state before any authorization change.
                await db.SaveChangesAsync(ct);
                if (hosts.Length == 0)
                    return "Private key saved securely for first-host verification. Add a host to activate it.";
            }

            var pins = new System.Collections.Generic.Dictionary<int, string>();
            var seed = hosts[0];

            // Generated keys are enrolled using the existing configured credentials.
            // Imported keys must already be authorized.
            if (mode != "key" && candidate.Generated)
            {
                stage = "public key enrollment on " + seed.Hostname;
                ProxmoxSshAccess.Material bootstrap;
                if (cluster.UseSshKey)
                    bootstrap = ProxmoxSshAccess.Create(seed, cluster, encryption);
                else if (IsRootApiLogin(cluster.Username))
                    bootstrap = ProxmoxSshAccess.Password(seed.HostAddress, "root",
                        encryption.Decrypt(cluster.PasswordHash), seed.SshHostFingerprint);
                else
                    return GenerationRequiresRootHint;

                using var ssh = new ProxmoxSshClient(bootstrap);
                await ConnectNodeAsync(ssh, seed, ct, requireRoot: true);
                pins[seed.Id] = ssh.ObservedFingerprint ??
                    throw new InvalidOperationException("Missing SSH server fingerprint.");

                // Only append to the actual shared root authorization file.
                // Never overwrite, chmod, replace or copy Proxmox's own keys.
                const string shared = "/etc/pve/priv/authorized_keys";
                string line = candidate.PublicKey;
                string keyPart = line;
                if (line.StartsWith("from=\"", StringComparison.Ordinal))
                {
                    int end = line.IndexOf("\" ", StringComparison.Ordinal);
                    if (end < 6 || !candidate.Generated ||
                        ProxmoxSshAccess.NormalizeSourceAddress(line[6..end]) != line[6..end])
                        throw new InvalidOperationException("Invalid public key source restriction.");
                    keyPart = line[(end + 2)..];
                }
                if (keyPart.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '+' or '/' or '=')))
                    throw new InvalidOperationException("Unexpected public key characters.");
                string command = "set -eu; " +
                    "test -f " + shared + "; " +
                    "test \"$(readlink -f /root/.ssh/authorized_keys)\" = " + shared + "; " +
                    "if ! grep -Fqx -- '" + line + "' " + shared + "; then " +
                    "printf '\\n%s\\n' '" + line + "' >> " + shared + "; fi; " +
                    "grep -Fqx -- '" + line + "' " + shared;
                Run(ssh, command, ct);
            }

            foreach (var host in hosts)
            {
                stage = "key verification for " + host.Hostname;
                string? pin = host.SshHostFingerprint;
                if (pins.TryGetValue(host.Id, out var observed)) pin = observed;
                pins[host.Id] = await VerifyNodeAsync(host,
                    ProxmoxSshAccess.Key(host.HostAddress, candidate, pin), ct, requireRoot: true);
            }

            foreach (var host in hosts) host.SshHostFingerprint = pins[host.Id];
            ActivateVerifiedKey(cluster, candidate, encryption, clearPending: mode != "key");
            await db.SaveChangesAsync(ct);
            return "Shared root SSH key verified on every configured host and selected.";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            // Do not return or log exception bodies: key parser errors or
            // transport diagnostics may contain sensitive input.
            // Prevent the caller from saving unsaved credential changes
            // after a failed final database write.
            db.ChangeTracker.Clear();
            return "SSH configuration failed during " + stage +
                ". The previously saved authentication method remains selected. " +
                "If a key is pending, retry it in SSH authentication settings.";
        }
    }
}
