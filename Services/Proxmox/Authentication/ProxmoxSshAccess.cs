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
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Net;
using System.Net.Sockets;
using System.Globalization;
using BareProx.Models;
using Renci.SshNet;

namespace BareProx.Services;

// Independent SSH/SFTP connection state for each client; no automatic password fallback.
internal static class ProxmoxSshAccess
{
    internal sealed record Credential(string PrivateKey, string? Passphrase,
        string PublicKey, string Fingerprint, bool Generated);

    internal sealed record Material(Renci.SshNet.ConnectionInfo Connection, PrivateKeyFile? Key, string? Pin);

    private static string Purpose(ProxmoxCluster cluster) =>
        $"BareProx.ProxmoxSshCredential.v1:{cluster.Id}";

    internal static string Protect(ProxmoxCluster cluster, Credential credential, IEncryptionService encryption) =>
        encryption.ProtectSshCredential(JsonSerializer.Serialize(credential), Purpose(cluster));

    internal static Credential Read(ProxmoxCluster cluster, string? envelope, IEncryptionService encryption)
    {
        if (string.IsNullOrWhiteSpace(envelope))
            throw new InvalidOperationException("No SSH key is configured for this Proxmox cluster.");
        var credential = JsonSerializer.Deserialize<Credential>(
            encryption.UnprotectSshCredential(envelope, Purpose(cluster)));
        if (credential is null || string.IsNullOrWhiteSpace(credential.PrivateKey) ||
            string.IsNullOrWhiteSpace(credential.Fingerprint))
            throw new InvalidOperationException("Invalid Proxmox SSH credential.");
        return credential;
    }

    internal static string PasswordUsername(ProxmoxCluster cluster) =>
        (cluster.Username ?? "").Split('@')[0];

    internal static string Username(ProxmoxCluster cluster) =>
        cluster.UseSshKey ? "root" : PasswordUsername(cluster);

    internal static Material Create(ProxmoxHost host, ProxmoxCluster cluster, IEncryptionService encryption)
    {
        if (host.ClusterId != cluster.Id || string.IsNullOrWhiteSpace(host.HostAddress))
            throw new InvalidOperationException("Proxmox SSH host does not belong to the selected cluster.");
        if (!cluster.UseSshKey)
            return Password(host.HostAddress, PasswordUsername(cluster), encryption.Decrypt(cluster.PasswordHash),
                host.SshHostFingerprint);
        var credential = Read(cluster, cluster.SshCredentialEnc, encryption);
        if (string.IsNullOrWhiteSpace(host.SshHostFingerprint) ||
            !string.Equals(credential.Fingerprint, cluster.SshKeyFingerprint, StringComparison.Ordinal))
            throw new InvalidOperationException("Proxmox SSH key identity is incomplete. Verify this host in Settings.");
        return Key(host.HostAddress, credential, host.SshHostFingerprint);
    }

    // Reject the offered key during key exchange, before authentication.
    internal static async Task<string> ProbeFingerprintAsync(ProxmoxHost host, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(host.HostAddress))
            throw new InvalidOperationException("Proxmox host address is missing.");
        string? fingerprint = null;
        using var none = new NoneAuthenticationMethod("root");
        using var ssh = new SshClient(new Renci.SshNet.ConnectionInfo(host.HostAddress, "root", none)
            { Timeout = TimeSpan.FromSeconds(15) });
        ssh.HostKeyReceived += (_, e) =>
        {
            fingerprint = "SHA256:" + e.FingerPrintSHA256;
            e.CanTrust = false;
        };
        try { await ssh.ConnectAsync(ct); }
        catch (Renci.SshNet.Common.SshConnectionException) when (fingerprint is not null && !ct.IsCancellationRequested) { }
        ct.ThrowIfCancellationRequested();
        return fingerprint ?? throw new InvalidOperationException("No SSH server fingerprint was received.");
    }

    // Only the confirmed recovery path may override an existing host pin.
    internal static Material ForConfirmedFingerprint(ProxmoxHost host, ProxmoxCluster cluster,
        IEncryptionService encryption, string fingerprint)
    {
        if (host.ClusterId != cluster.Id || string.IsNullOrWhiteSpace(fingerprint))
            throw new InvalidOperationException("Invalid SSH host key confirmation.");
        if (!cluster.UseSshKey)
            return Password(host.HostAddress, PasswordUsername(cluster),
                encryption.Decrypt(cluster.PasswordHash), fingerprint);
        var credential = Read(cluster, cluster.SshCredentialEnc, encryption);
        if (!string.Equals(credential.Fingerprint, cluster.SshKeyFingerprint, StringComparison.Ordinal))
            throw new InvalidOperationException("Invalid configured SSH key.");
        return Key(host.HostAddress, credential, fingerprint);
    }

    internal static Material Password(string address, string username, string password, string? pin)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
            throw new InvalidOperationException("Proxmox SSH password credentials are unavailable.");
        return new(new PasswordConnectionInfo(address, username, password), null, pin);
    }

    private static PrivateKeyFile Parse(string text, string? passphrase)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 32768 || (passphrase?.Length ?? 0) > 1024)
            throw new InvalidOperationException("Invalid SSH private key or passphrase.");
        byte[] bytes = Encoding.UTF8.GetBytes(text.Trim() + "\n");
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            return new PrivateKeyFile(stream, string.IsNullOrEmpty(passphrase) ? null : passphrase);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static Material Key(string address, Credential credential, string? pin)
    {
        var key = Parse(credential.PrivateKey, credential.Passphrase);
        try { return new(new PrivateKeyConnectionInfo(address, "root", key), key, pin); }
        catch { key.Dispose(); throw; }
    }

    // Accept a single literal IP or CIDR, never arbitrary SSH options.
    internal static string? NormalizeSourceAddress(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return null;
        string value = source.Trim();
        if (value.Length > 80 || value.Any(c => !(char.IsAsciiHexDigit(c) || c is ':' or '.' or '/')))
            throw new InvalidOperationException("Use one IPv4/IPv6 address or CIDR network.");
        var parts = value.Split('/');
        if (parts.Length > 2 || !IPAddress.TryParse(parts[0], out var ip) ||
            ip.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
            throw new InvalidOperationException("Invalid source address.");
        if (parts.Length == 1) return ip.ToString();
        int max = ip.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int prefix) ||
            prefix < 0 || prefix > max)
            throw new InvalidOperationException("Invalid source CIDR prefix.");
        return ip + "/" + prefix.ToString(CultureInfo.InvariantCulture);
    }

    internal static Credential Prepare(string? privateKey, string? passphrase, string? sourceAddress = null)
    {
        bool generated = string.IsNullOrWhiteSpace(privateKey);
        if (generated)
        {
            using var rsa = RSA.Create(3072);
            privateKey = rsa.ExportRSAPrivateKeyPem();
            passphrase = null;
        }
        using var key = Parse(privateKey!, passphrase);
        byte[] data = key.HostKeyAlgorithms.First().Data;
        if (data.Length < 5)
            throw new InvalidOperationException("Unsupported SSH public key.");
        uint nameLength = BinaryPrimitives.ReadUInt32BigEndian(data);
        if (nameLength == 0 || nameLength > 128 || nameLength > data.Length - 4)
            throw new InvalidOperationException("Invalid SSH public key.");
        string algorithm = Encoding.ASCII.GetString(data, 4, (int)nameLength);
        if (algorithm is not ("ssh-rsa" or "ssh-ed25519" or "ecdsa-sha2-nistp256" or "ecdsa-sha2-nistp384" or "ecdsa-sha2-nistp521"))
            throw new InvalidOperationException("Unsupported SSH public key algorithm.");
        string publicKey = algorithm + " " + Convert.ToBase64String(data) +
            " bareprox-" + Guid.NewGuid().ToString("N");
        string? source = NormalizeSourceAddress(sourceAddress);
        if (source is not null)
        {
            if (!generated)
                throw new InvalidOperationException("Source restrictions require a newly generated key.");
            publicKey = "from=\"" + source + "\" " + publicKey;
        }
        string fingerprint = "SHA256:" + Convert.ToBase64String(SHA256.HashData(data)).TrimEnd('=');
        return new(privateKey!, passphrase, publicKey, fingerprint, generated);
    }

    internal static ProxmoxHost FindHost(ProxmoxCluster cluster, string address, string? node = null) =>
        cluster.Hosts.Single(h => string.Equals(h.HostAddress, address, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(node) || string.Equals(h.Hostname, node, StringComparison.OrdinalIgnoreCase)));
}

internal sealed class ProxmoxSshClient : SshClient
{
    private readonly ProxmoxSshAccess.Material _material;
    internal string? ObservedFingerprint { get; private set; }

    internal ProxmoxSshClient(ProxmoxHost host, ProxmoxCluster cluster, IEncryptionService encryption)
        : this(ProxmoxSshAccess.Create(host, cluster, encryption)) { }

    internal ProxmoxSshClient(ProxmoxSshAccess.Material material) : base(material.Connection)
    {
        _material = material;
        HostKeyReceived += (_, e) =>
        {
            string observed = "SHA256:" + e.FingerPrintSHA256;
            string? expected = material.Pin ?? ObservedFingerprint;
            e.CanTrust = string.IsNullOrEmpty(expected) ||
                string.Equals(observed, expected, StringComparison.Ordinal);
            if (e.CanTrust) ObservedFingerprint = observed;
        };
    }

    protected override void Dispose(bool disposing)
    {
        try { base.Dispose(disposing); }
        finally { if (disposing) _material?.Key?.Dispose(); }
    }
}

internal sealed class ProxmoxSftpClient : SftpClient
{
    private readonly ProxmoxSshAccess.Material _material;

    internal ProxmoxSftpClient(ProxmoxHost host, ProxmoxCluster cluster, IEncryptionService encryption)
        : this(ProxmoxSshAccess.Create(host, cluster, encryption)) { }

    private ProxmoxSftpClient(ProxmoxSshAccess.Material material) : base(material.Connection)
    {
        _material = material;
        string? observed = null;
        HostKeyReceived += (_, e) =>
        {
            string fingerprint = "SHA256:" + e.FingerPrintSHA256;
            string? expected = material.Pin ?? observed;
            e.CanTrust = string.IsNullOrEmpty(expected) ||
                string.Equals(fingerprint, expected, StringComparison.Ordinal);
            if (e.CanTrust) observed = fingerprint;
        };
    }

    protected override void Dispose(bool disposing)
    {
        try { base.Dispose(disposing); }
        finally { if (disposing) _material?.Key?.Dispose(); }
    }
}
