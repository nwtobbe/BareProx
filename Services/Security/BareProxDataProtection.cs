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

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;

namespace BareProx.Services.Security;

/// <summary>
/// Stores ASP.NET Core authentication/antiforgery keys in /config/keyring
/// and protects new keys using a separate durable certificate on /config.
/// Neither the certificate nor the key ring may be silently replaced.
/// </summary>
public static class BareProxDataProtection
{
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectory = PrivateFile | UnixFileMode.UserExecute;

    public static void Configure(
        IServiceCollection services, string dataRoot, string configRoot, string password)
    {
        if (password.Length != 32)
            throw new InvalidOperationException(
                "The persistent Encryption:Key must be available before Data Protection starts.");

        var ringPath = Path.Combine(configRoot, "keyring");
        EnsurePrivateDirectory(ringPath);
        ImportLegacyRingIfAvailable(ringPath, dataRoot);

        var protectorDirectory = Path.Combine(configRoot, "DataProtection");
        EnsurePrivateDirectory(protectorDirectory);
        var protectorPath = Path.Combine(protectorDirectory, "data-protection.pfx");
        if (!File.Exists(protectorPath))
        {
            // An old encrypted ring must never be paired with a new private key:
            // it could make existing authentication/antiforgery payloads unreadable.
            foreach (var file in Directory.EnumerateFiles(ringPath, "*.xml"))
            {
                RejectSymlink(file);
                if (new FileInfo(file).Length > 1024 * 1024 ||
                    File.ReadAllText(file).Contains("<encryptedSecret",
                        StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        "Data Protection certificate missing while a protected/unknown key ring exists. " +
                        "Restore /config/DataProtection from backup; do not regenerate the key ring.");
            }
            CreateProtectorOnce(protectorPath, password);
        }

        RejectSymlink(protectorPath);
        RestrictFile(protectorPath);
        var certificate = X509CertificateLoader.LoadPkcs12FromFile(
            protectorPath, password, X509KeyStorageFlags.EphemeralKeySet);
        using (var rsa = certificate.GetRSAPrivateKey())
        {
            if (rsa is null || certificate.NotAfter.ToUniversalTime() <= DateTime.UtcNow)
                throw new InvalidOperationException(
                    "Persistent Data Protection certificate is invalid, expired or lacks its RSA private key.");
        }

        // Do not change the application discriminator: older cookies must still
        // resolve using the same /app content root and imported ring entries.
        services.AddDataProtection()
            .PersistKeysToFileSystem(new DirectoryInfo(ringPath))
            .ProtectKeysWithCertificate(certificate);
    }

    private static void EnsurePrivateDirectory(string path)
    {
        if (Directory.Exists(path))
            RejectSymlink(path);
        else
            Directory.CreateDirectory(path);
        if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(path, PrivateDirectory);
    }

    private static void RejectSymlink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException(
                "A Data Protection directory or file must not be a symbolic link: " + path);
    }

    private static void RestrictFile(string path)
    {
        if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(path, PrivateFile);
    }

    private static void ImportLegacyRingIfAvailable(string ringPath, string dataRoot)
    {
        // Previously created rings may exist either in the first persistent
        // /data implementation or in the old, unmounted container home.
        // Copy keys without ever deleting the originals or overwriting
        // distinct existing IDs. Operators must export container-home keys
        // before recreating an old Docker container, since that home is ephemeral.
        var legacyDirectories = new[]
        {
            Path.Combine(dataRoot, "DataProtection-Keys"),
            "/home/bareprox/.aspnet/DataProtection-Keys"
        };
        foreach (var legacyPath in legacyDirectories)
        {
            if (!Directory.Exists(legacyPath))
                continue;

            RejectSymlink(legacyPath);
            foreach (var source in Directory.EnumerateFiles(legacyPath, "key-*.xml"))
            {
                RejectSymlink(source);
                if (new FileInfo(source).Length > 1024 * 1024)
                    throw new InvalidOperationException(
                        "Legacy Data Protection key exceeds the import size limit.");

                var destination = Path.Combine(ringPath, Path.GetFileName(source));
                if (File.Exists(destination))
                {
                    RejectSymlink(destination);
                    if (!File.ReadAllBytes(source).AsSpan()
                            .SequenceEqual(File.ReadAllBytes(destination)))
                        throw new InvalidOperationException(
                            "Conflicting Data Protection key ID; manual recovery is required.");
                    continue;
                }

                File.Copy(source, destination, overwrite: false);
                RestrictFile(destination);
            }
        }
    }

    private static void CreateProtectorOnce(string path, string password)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var rsa = RSA.Create(3072);
            var request = new CertificateRequest(
                "CN=BareProx Data Protection", rsa, HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(
                new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(
                new X509KeyUsageExtension(X509KeyUsageFlags.KeyEncipherment, true));
            using var certificate = request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(20));
            var payload = certificate.Export(X509ContentType.Pkcs12, password);
            try
            {
                using (var output = new FileStream(temporary, FileMode.CreateNew,
                           FileAccess.Write, FileShare.None))
                {
                    output.Write(payload);
                    output.Flush(flushToDisk: true);
                }
                RestrictFile(temporary);
                // No overwrite: a concurrent or restored protector wins.
                File.Move(temporary, path, overwrite: false);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(payload);
            }
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }
}
