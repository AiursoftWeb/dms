using System.Diagnostics;
using Aiursoft.DMS.Services.Authentication;

namespace Aiursoft.DMS.Tests;

[TestClass]
public sealed class SshSigVerifierTests
{
    [TestMethod]
    public async Task SoftwareSignatureVerifiesAndWrongPurposeOrMessageDoesNot()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("需要 Linux OpenSSH。");
        var dir = Directory.CreateTempSubdirectory("dms-sshsig-test-");
        try
        {
            var path = Path.Combine(dir.FullName, "key");
            await Run("-q", "-t", "ed25519", "-N", "", "-f", path);
            var messagePath = Path.Combine(dir.FullName, "message");
            await File.WriteAllTextAsync(messagePath, "test-message");
            await Run("-Y", "sign", "-n", "dms-test", "-f", path, messagePath);
            var signature = await File.ReadAllTextAsync(messagePath + ".sig");
            var publicKey = await File.ReadAllTextAsync(path + ".pub");
            var evidence = await SshSigVerifier.VerifyAsync(publicKey, signature, "test-message", "dms-test", true, default);
            Assert.IsNotNull(evidence);
            Assert.AreEqual("ssh-ed25519", evidence.KeyType);
            Assert.IsNull(evidence.UserPresent);
            Assert.IsNull(evidence.UserVerified);
            Assert.IsNull(await SshSigVerifier.VerifyAsync(publicKey, signature, "other-message", "dms-test", true, default));
            Assert.IsNull(await SshSigVerifier.VerifyAsync(publicKey, signature, "test-message", "other-purpose", true, default));
            Assert.IsNull(await SshSigVerifier.VerifyAsync(publicKey, signature + "garbage", "test-message", "dms-test", true, default));
            Assert.IsNull(await SshSigVerifier.VerifyAsync(publicKey, new string('A', 20000), "test-message", "dms-test", true, default));
        }
        finally { dir.Delete(true); }
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("-----BEGIN SSH SIGNATURE-----\nAAAAAA==\n-----END SSH SIGNATURE-----")]
    [DataRow("-----BEGIN SSH SIGNATURE-----\n!!!!\n-----END SSH SIGNATURE-----")]
    public async Task MalformedSignaturesAreRejected(string signature)
    {
        const string publicKey = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIHpyp+C8Ia2B6RVM1UCr5HG+EtGR2xz5OF05P9kPz84D";
        Assert.IsNull(await SshSigVerifier.VerifyAsync(publicKey, signature, "test", "dms-test", true, default));
    }

    [TestMethod]
    [DataRow((byte)0, false, false)]
    [DataRow((byte)1, true, false)]
    [DataRow((byte)5, true, true)]
    public async Task SecurityKeyFlagsAreCryptographicallyVerified(byte flags, bool present, bool verified)
    {
        // 软件构造协议测试向量，不作为真实硬件证明。
        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var point = key.ExportParameters(false).Q;
        byte[] publicPoint = [4, ..point.X!, ..point.Y!];
        const string type = "sk-ecdsa-sha2-nistp256@openssh.com";
        var publicBlob = Pack(Text(type), Text("nistp256"), publicPoint, Text("ssh:"));
        var signed = Combine(Text("SSHSIG"), Pack(Text("dms-test"), [], Text("sha256"), Hash(Text("test"))));
        var authenticationData = Combine(Hash(Text("ssh:")), [flags, 0, 0, 0, 7], Hash(signed));
        var signature = key.SignData(authenticationData, System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var inner = Combine(Pack(Text(type), Pack(Mpint(signature[..32]), Mpint(signature[32..]))), [flags, 0, 0, 0, 7]);
        var blob = Combine(Text("SSHSIG"), [0, 0, 0, 1], Pack(publicBlob, Text("dms-test"), [], Text("sha256"), inner));
        var armor = "-----BEGIN SSH SIGNATURE-----\n" + Convert.ToBase64String(blob) + "\n-----END SSH SIGNATURE-----";
        var publicKey = type + " " + Convert.ToBase64String(publicBlob);
        var evidence = await SshSigVerifier.VerifyAsync(publicKey, armor, "test", "dms-test", false, default);
        Assert.IsNotNull(evidence);
        Assert.AreEqual(present, evidence.UserPresent);
        Assert.AreEqual(verified, evidence.UserVerified);
        Assert.AreEqual(7u, evidence.Counter);
        Assert.AreEqual(present, await SshSigVerifier.VerifyAsync(publicKey, armor, "test", "dms-test", true, default) != null);
        blob[^5] ^= 1;
        var tampered = "-----BEGIN SSH SIGNATURE-----\n" + Convert.ToBase64String(blob) + "\n-----END SSH SIGNATURE-----";
        Assert.IsNull(await SshSigVerifier.VerifyAsync(publicKey, tampered, "test", "dms-test", false, default));
    }

    private static byte[] Text(string value) => System.Text.Encoding.UTF8.GetBytes(value);
    private static byte[] Hash(byte[] value) => System.Security.Cryptography.SHA256.HashData(value);
    private static byte[] Combine(params byte[][] values) => values.SelectMany(value => value).ToArray();
    private static byte[] Pack(params byte[][] values)
    {
        using var stream = new MemoryStream();
        foreach (var value in values)
        {
            var size = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(size, (uint)value.Length);
            stream.Write(size);
            stream.Write(value);
        }
        return stream.ToArray();
    }
    private static byte[] Mpint(byte[] value)
    {
        value = value.SkipWhile(b => b == 0).ToArray();
        return value.Length > 0 && value[0] >= 128 ? [0, ..value] : value;
    }

    private static async Task Run(params string[] args)
    {
        var start = new ProcessStartInfo("/usr/bin/ssh-keygen") { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        await process.WaitForExitAsync();
        Assert.AreEqual(0, process.ExitCode, await process.StandardError.ReadToEndAsync());
    }
}
