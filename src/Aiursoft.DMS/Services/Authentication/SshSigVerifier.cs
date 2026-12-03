using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using Aiursoft.DMS.Contracts;

namespace Aiursoft.DMS.Services.Authentication;

public sealed record SshSigEvidence(string KeyType, bool? UserPresent, bool? UserVerified, uint? Counter);

public static class SshSigVerifier
{
    public static async Task<SshSigEvidence?> VerifyAsync(string publicKey, string signature, string message,
        string signatureNamespace, bool requirePresence, CancellationToken token)
    {
        SshSigEvidence evidence;
        try
        {
            if (signature.Length > 16384 || signatureNamespace.Length is 0 or > 128) return null;
            var canonical = SshPublicKey.Parse(publicKey).Key;
            var parts = canonical.Split(' ');
            var armor = signature.Trim();
            const string begin = "-----BEGIN SSH SIGNATURE-----";
            const string end = "-----END SSH SIGNATURE-----";
            if (!armor.StartsWith(begin, StringComparison.Ordinal) || !armor.EndsWith(end, StringComparison.Ordinal)) return null;
            var blob = Convert.FromBase64String(armor[begin.Length..^end.Length]);
            evidence = Parse(blob, Convert.FromBase64String(parts[1]), parts[0], signatureNamespace);
            if (requirePresence && evidence.KeyType.StartsWith("sk-", StringComparison.Ordinal) && evidence.UserPresent != true) return null;
        }
        catch (Exception error) when (error is ArgumentException or FormatException or InvalidDataException or OverflowException)
        {
            return null;
        }

        var directory = Directory.CreateTempSubdirectory("dms-sshsig-");
        try
        {
            if (OperatingSystem.IsLinux()) File.SetUnixFileMode(directory.FullName,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var signers = Path.Combine(directory.FullName, "signers");
            var proof = Path.Combine(directory.FullName, "signature");
            await File.WriteAllTextAsync(signers, "employee " + SshPublicKey.Parse(publicKey).Key + "\n", token);
            await File.WriteAllTextAsync(proof, signature.Trim() + "\n", token);
            var start = new ProcessStartInfo("/usr/bin/ssh-keygen")
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { "-Y", "verify", "-f", signers, "-I", "employee", "-n", signatureNamespace, "-s", proof }
            };
            using var process = Process.Start(start) ?? throw new IOException("Cannot start SSH signature verifier.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
                await process.StandardInput.WriteAsync(message.AsMemory(), timeout.Token);
                process.StandardInput.Close();
                await process.WaitForExitAsync(timeout.Token);
                await Task.WhenAll(stdout, stderr);
                return process.ExitCode == 0 ? evidence : null;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(CancellationToken.None);
                }
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    // 只解析格式和签名证据；调用者必须在 OpenSSH 验签成功后才信任这些字段。
    private static SshSigEvidence Parse(byte[] blob, byte[] expectedKey, string keyType, string expectedNamespace)
    {
        var reader = new Reader(blob);
        if (!reader.Bytes(6).SequenceEqual("SSHSIG"u8) || reader.UInt32() != 1) throw new InvalidDataException();
        if (!reader.String().SequenceEqual(expectedKey) || reader.Text() != expectedNamespace) throw new InvalidDataException();
        reader.String(); // 协议预留字段由 OpenSSH 参与验签，本阶段不解释其语义。
        if (reader.Text() is not ("sha256" or "sha512")) throw new InvalidDataException();
        var inner = new Reader(reader.String().ToArray());
        reader.End();
        var algorithm = inner.Text();
        var validAlgorithm = keyType == "ssh-rsa" ? algorithm is "rsa-sha2-256" or "rsa-sha2-512" : algorithm == keyType;
        if (!validAlgorithm || inner.String().Length == 0) throw new InvalidDataException();
        bool? up = null;
        bool? uv = null;
        uint? counter = null;
        if (keyType is "sk-ssh-ed25519@openssh.com" or "sk-ecdsa-sha2-nistp256@openssh.com")
        {
            var flags = inner.Bytes(1)[0];
            up = (flags & 0x01) != 0;
            uv = (flags & 0x04) != 0;
            counter = inner.UInt32();
        }
        inner.End();
        return new SshSigEvidence(keyType, up, uv, counter);
    }

    private sealed class Reader(byte[] data)
    {
        private int _offset;
        public ReadOnlySpan<byte> Bytes(int count)
        {
            if (count < 0 || count > data.Length - _offset) throw new InvalidDataException();
            var result = data.AsSpan(_offset, count);
            _offset += count;
            return result;
        }
        public uint UInt32() => BinaryPrimitives.ReadUInt32BigEndian(Bytes(4));
        public ReadOnlySpan<byte> String() => Bytes(checked((int)UInt32()));
        public string Text() => new UTF8Encoding(false, true).GetString(String());
        public void End() { if (_offset != data.Length) throw new InvalidDataException(); }
    }
}
