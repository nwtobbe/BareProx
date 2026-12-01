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
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace BareProx.Services
{
    public sealed class EncryptionService : IEncryptionService
    {
        private readonly string _key;
        private readonly ILogger<EncryptionService> _logger;

        public EncryptionService(IConfiguration config, ILogger<EncryptionService> logger)
        {
            _key = config["Encryption:Key"] ?? throw new InvalidOperationException("Missing Encryption key in configuration.");
            if (_key.Length != 32)
                throw new InvalidOperationException("Encryption key must be exactly 32 characters long.");
            _logger = logger;
        }

        // SSH secrets use authenticated encryption; existing password format is unchanged.
        public string ProtectSshCredential(string plaintext, string purpose)
        {
            byte[] key = HMACSHA256.HashData(Encoding.UTF8.GetBytes(_key),
                Encoding.UTF8.GetBytes("BareProx.ProxmoxSshCredential.v1"));
            byte[] clear = Encoding.UTF8.GetBytes(plaintext);
            byte[] envelope = new byte[28 + clear.Length];
            RandomNumberGenerator.Fill(envelope.AsSpan(0, 12));
            try
            {
                using var aes = new AesGcm(key, 16);
                aes.Encrypt(envelope.AsSpan(0, 12), clear, envelope.AsSpan(28),
                    envelope.AsSpan(12, 16), Encoding.UTF8.GetBytes(purpose));
                return "ssh1:" + Convert.ToBase64String(envelope);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                CryptographicOperations.ZeroMemory(clear);
            }
        }

        public string UnprotectSshCredential(string ciphertext, string purpose)
        {
            if (string.IsNullOrEmpty(ciphertext) || !ciphertext.StartsWith("ssh1:", StringComparison.Ordinal))
                throw new CryptographicException("Invalid SSH credential envelope.");
            byte[] envelope = Convert.FromBase64String(ciphertext[5..]);
            if (envelope.Length <= 28 || envelope.Length > 131072)
                throw new CryptographicException("Invalid SSH credential envelope.");
            byte[] key = HMACSHA256.HashData(Encoding.UTF8.GetBytes(_key),
                Encoding.UTF8.GetBytes("BareProx.ProxmoxSshCredential.v1"));
            byte[] clear = new byte[envelope.Length - 28];
            try
            {
                using var aes = new AesGcm(key, 16);
                aes.Decrypt(envelope.AsSpan(0, 12), envelope.AsSpan(28),
                    envelope.AsSpan(12, 16), clear, Encoding.UTF8.GetBytes(purpose));
                return Encoding.UTF8.GetString(clear);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                CryptographicOperations.ZeroMemory(clear);
            }
        }

        public string Encrypt(string plainText)
        {
            using var aes = Aes.Create();
            aes.Key = Encoding.UTF8.GetBytes(_key);
            aes.GenerateIV();

            using var encryptor = aes.CreateEncryptor();
            var plainBytes = Encoding.UTF8.GetBytes(plainText);
            var encrypted = encryptor.TransformFinalBlock(plainBytes, 0, plainBytes.Length);

            var result = new byte[aes.IV.Length + encrypted.Length];
            Buffer.BlockCopy(aes.IV, 0, result, 0, aes.IV.Length);
            Buffer.BlockCopy(encrypted, 0, result, aes.IV.Length, encrypted.Length);

            return Convert.ToBase64String(result);
        }

        public string Decrypt(string cipherText)
        {
            if (string.IsNullOrEmpty(cipherText)) return cipherText;

            try
            {
                var fullCipher = Convert.FromBase64String(cipherText);
                using var aes = Aes.Create();
                aes.Key = Encoding.UTF8.GetBytes(_key);

                int ivLength = aes.BlockSize / 8;
                if (fullCipher.Length <= ivLength)
                    throw new CryptographicException("Cipher text too short.");

                var iv = new byte[ivLength];
                var cipher = new byte[fullCipher.Length - ivLength];
                Buffer.BlockCopy(fullCipher, 0, iv, 0, ivLength);
                Buffer.BlockCopy(fullCipher, ivLength, cipher, 0, cipher.Length);
                aes.IV = iv;

                using var decryptor = aes.CreateDecryptor();
                var decrypted = decryptor.TransformFinalBlock(cipher, 0, cipher.Length);
                return Encoding.UTF8.GetString(decrypted);
            }
            catch (FormatException fe) when (LogAndContinue(fe, LogLevel.Warning, "Invalid Base64 in encrypted text. Returning original input."))
            {
                return cipherText;
            }
            catch (OverflowException oe) when (LogAndContinue(oe, LogLevel.Warning, "Numeric overflow during decryption. Returning original input."))
            {
                return cipherText;
            }
            catch (CryptographicException ce) when (LogAndContinue(ce, LogLevel.Error, "Cryptographic error during decryption. Returning original input."))
            {
                return cipherText;
            }
            catch (Exception ex) when (LogAndContinue(ex, LogLevel.Error, "Unexpected error during decryption. Returning original input."))
            {
                return cipherText;
            }
        }

        // Helper that logs and returns false so the catch body still runs
        private bool LogAndContinue(Exception ex, LogLevel level, string message)
        {
            _logger.Log(level, ex, message);
            return false;
        }
    }
}
