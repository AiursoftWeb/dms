using System.Text;
using System.Text.Json;
using Aiursoft.DMS.Client;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Workflows;
using Aiursoft.DMS.Workflows.Operations;

namespace Aiursoft.DMS.Tests;

[TestClass]
public sealed class BoxSecretFileTests
{
    private static readonly DateOnly FixedToday = new(2026, 12, 2);

    [TestMethod]
    public async Task AtomicUpdateWritesMetadataPreservesCommentsAndReturnsOnlyMetadata()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Box is a Linux deployment.");
            return;
        }
        using var fixture = new Fixture();
        var original = "# comment\nCLOUDFLARE_API_TOKEN=synthetic-secret-agreed\nPG=other-value\nEMPTY=\n";
        File.WriteAllText(fixture.Env, original);
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        File.SetUnixFileMode(fixture.Env, mode);
        var file = new BoxSecretFile(fixture.Directory.FullName, fixture.Transport, () => FixedToday);

        var initialList = file.List().Keys;
        CollectionAssert.AreEqual(new[]
        {
            ("CLOUDFLARE_API_TOKEN", true, BoxSecretMetadataState.Unannotated),
            ("EMPTY", false, BoxSecretMetadataState.Unannotated),
            ("PG", true, BoxSecretMetadataState.Unannotated)
        }, initialList.Select(key => (key.Name, key.Configured, key.MetadataState!.Value)).ToArray());

        Assert.IsFalse(file.Summary("EMPTY").Configured);
        Assert.IsFalse(file.Summary("MISSING").Configured);
        var summary = file.Summary("CLOUDFLARE_API_TOKEN");
        Assert.AreEqual("CLOUDFLARE_API_TOKEN", summary.Name);
        Assert.IsTrue(summary.Configured);
        Assert.AreEqual("0123456789abcdef", summary.Fingerprint);
        Assert.AreEqual(BoxSecretMetadataState.Unannotated, summary.MetadataState);
        Assert.IsFalse(JsonSerializer.Serialize(summary).Contains("synthetic-secret", StringComparison.Ordinal));

        var id = Guid.NewGuid();
        fixture.Transport.Value = "new-$value=& with spaces";
        var setInput = BoxSetSecretInput.Create("CLOUDFLARE_API_TOKEN", "2027-06-01", "Cloudflare DNS API token (https://dash.cloudflare.com)");
        var receipt = await file.SetAsync(setInput, id, CancellationToken.None);
        Assert.AreEqual("CLOUDFLARE_API_TOKEN", receipt.Name);
        Assert.AreEqual(mode, File.GetUnixFileMode(fixture.Env));

        var expectedAfterFirst =
            "# comment\n" +
            "# @dms expires=2027-06-01 updated=2026-12-02 note=Cloudflare DNS API token (https://dash.cloudflare.com)\n" +
            "CLOUDFLARE_API_TOKEN=new-$value=& with spaces\n" +
            "PG=other-value\n" +
            "EMPTY=\n";
        Assert.AreEqual(expectedAfterFirst, File.ReadAllText(fixture.Env));

        var listedCf = file.List().Keys.Single(k => k.Name == "CLOUDFLARE_API_TOKEN");
        Assert.AreEqual("2027-06-01", listedCf.ExpiresAt);
        Assert.AreEqual("2026-12-02", listedCf.UpdatedAt);
        Assert.AreEqual("Cloudflare DNS API token (https://dash.cloudflare.com)", listedCf.Note);

        var updatedSummary = file.Summary("CLOUDFLARE_API_TOKEN");
        Assert.AreEqual(BoxSecretMetadataState.Dated, updatedSummary.MetadataState);
        Assert.AreEqual("2027-06-01", updatedSummary.ExpiresAt);
        Assert.AreEqual("2026-12-02", updatedSummary.UpdatedAt);
        Assert.AreEqual("Cloudflare DNS API token (https://dash.cloudflare.com)", updatedSummary.Note);

        // Renewing without --note preserves existing note and updates metadata in place.
        fixture.Transport.Value = "rotated-secret-value";
        var renewInput = BoxSetSecretInput.Create("CLOUDFLARE_API_TOKEN", "2028-01-15");
        await file.SetAsync(renewInput, id, CancellationToken.None);
        var expectedAfterRenew =
            "# comment\n" +
            "# @dms expires=2028-01-15 updated=2026-12-02 note=Cloudflare DNS API token (https://dash.cloudflare.com)\n" +
            "CLOUDFLARE_API_TOKEN=rotated-secret-value\n" +
            "PG=other-value\n" +
            "EMPTY=\n";
        Assert.AreEqual(expectedAfterRenew, File.ReadAllText(fixture.Env));

        // Adding a brand-new key appends metadata + key cleanly.
        fixture.Transport.Value = "brand-new-secret";
        await file.SetAsync(BoxSetSecretInput.Create("NUGET_API_KEY", "never"), id, CancellationToken.None);
        var nugetSummary = file.Summary("NUGET_API_KEY");
        Assert.AreEqual(BoxSecretMetadataState.Never, nugetSummary.MetadataState);
        Assert.AreEqual("never", nugetSummary.ExpiresAt);

        var revealed = await file.PublishAsync("CLOUDFLARE_API_TOKEN", id, CancellationToken.None);
        Assert.AreEqual(receipt, revealed);
        Assert.AreEqual("rotated-secret-value", fixture.Transport.Published);
    }

    [TestMethod]
    public async Task SetMetadataUpdatesBatchWithoutTouchingSecretValues()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Box is a Linux deployment.");
            return;
        }
        using var fixture = new Fixture();
        var original =
            "# database section\n" +
            "DB_PASS=super$ecret=1 2 3\n" +
            "# @dms expires=2026-01-01 updated=2025-01-01 note=Old note\n" +
            "API_KEY=token-abc\n" +
            "# @dms bad syntax here\n" +
            "BROKEN_META=keep-value\n";
        File.WriteAllText(fixture.Env, original);
        File.SetUnixFileMode(fixture.Env, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var file = new BoxSecretFile(fixture.Directory.FullName, transport: null, () => FixedToday);
        var beforeAudit = file.Audit("BoxForTest", new DateTimeOffset(2026, 12, 2, 1, 0, 0, TimeSpan.Zero));
        Assert.IsTrue(beforeAudit.HasBoxEnv);
        Assert.AreEqual(3, beforeAudit.TotalKeys);
        Assert.AreEqual(1, beforeAudit.DatedCount);
        Assert.AreEqual(1, beforeAudit.UnannotatedCount);
        Assert.AreEqual(1, beforeAudit.InvalidCount);
        CollectionAssert.AreEqual(new[] { "DB_PASS" }, beforeAudit.UnannotatedKeys.ToArray());
        CollectionAssert.AreEqual(new[] { "BROKEN_META" }, beforeAudit.InvalidKeys.ToArray());

        // Missing key fails atomically without modifying disk.
        await Assert.ThrowsAsync<InvalidOperationException>(() => file.SetMetadataAsync(
            new BoxSetSecretMetadataInput([BoxSecretMetadataUpdate.Create("MISSING_KEY", "never")]),
            CancellationToken.None));
        Assert.AreEqual(original, File.ReadAllText(fixture.Env));

        // Batch update repairs invalid, annotates unannotated, and updates dated without touching values.
        var batchResult = await file.SetMetadataAsync(
            new BoxSetSecretMetadataInput([
                BoxSecretMetadataUpdate.Create("DB_PASS", "never"),
                BoxSecretMetadataUpdate.Create("API_KEY", "2027-03-15"),
                BoxSecretMetadataUpdate.Create("BROKEN_META", "2027-04-01", "Fixed metadata (https://example.com?a=1)")
            ]),
            CancellationToken.None);
        CollectionAssert.AreEqual(new[] { "API_KEY", "BROKEN_META", "DB_PASS" }, batchResult.UpdatedKeys.ToArray());

        var afterContent = File.ReadAllText(fixture.Env);
        var expected =
            "# database section\n" +
            "# @dms expires=never updated=2026-12-02\n" +
            "DB_PASS=super$ecret=1 2 3\n" +
            "# @dms expires=2027-03-15 updated=2026-12-02 note=Old note\n" +
            "API_KEY=token-abc\n" +
            "# @dms expires=2027-04-01 updated=2026-12-02 note=Fixed metadata (https://example.com?a=1)\n" +
            "BROKEN_META=keep-value\n";
        Assert.AreEqual(expected, afterContent);

        var afterAudit = file.Audit("BoxForTest", new DateTimeOffset(2026, 12, 2, 1, 0, 0, TimeSpan.Zero));
        Assert.AreEqual(0, afterAudit.UnannotatedCount);
        Assert.AreEqual(0, afterAudit.InvalidCount);
        Assert.AreEqual(1, afterAudit.NeverExpiresCount);
        Assert.AreEqual(2, afterAudit.DatedCount);
        var serializedAudit = JsonSerializer.Serialize(afterAudit);
        Assert.IsFalse(serializedAudit.Contains("super$ecret", StringComparison.Ordinal));
        Assert.IsFalse(serializedAudit.Contains("token-abc", StringComparison.Ordinal));
        Assert.IsFalse(serializedAudit.Contains("keep-value", StringComparison.Ordinal));
    }

    [TestMethod]
    public void MetadataParserHandlesValidEdgeCasesAndInvalidLinesGracefully()
    {
        var dated = BoxSecretFile.ParseMetadataLine("# @dms expires=2027-06-01 updated=2026-12-02 note=NuGet Key (https://nuget.org/a?b=c)");
        Assert.AreEqual(BoxSecretMetadataState.Dated, dated.State);
        Assert.AreEqual("2027-06-01", dated.ExpiresAt);
        Assert.AreEqual("2026-12-02", dated.UpdatedAt);
        Assert.AreEqual("NuGet Key (https://nuget.org/a?b=c)", dated.Note);

        var never = BoxSecretFile.ParseMetadataLine("  # @dms   expires=never ");
        Assert.AreEqual(BoxSecretMetadataState.Never, never.State);
        Assert.AreEqual("never", never.ExpiresAt);
        Assert.IsNull(never.UpdatedAt);
        Assert.IsNull(never.Note);

        foreach (var malformed in new[]
        {
            "# @dms",
            "# @dms updated=2026-12-02",
            "# @dms expires=2027-02-30",
            "# @dms expires=NEVER",
            "# @dms expires=never unknown=1",
            "# @dms expires=never expires=never",
            "# @dms expires=never note=",
            "# @dms expires=never note=" + new string('a', 121)
        })
        {
            var parsed = BoxSecretFile.ParseMetadataLine(malformed);
            Assert.AreEqual(BoxSecretMetadataState.Invalid, parsed.State, malformed);
        }
    }

    [TestMethod]
    public void BlankLineOrHumanCommentSeparatesMetadataFromKey()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Box is a Linux deployment.");
            return;
        }
        using var fixture = new Fixture();
        var content =
            "# @dms expires=2027-01-01\n" +
            "\n" +
            "SEPARATED_BY_BLANK=v1\n" +
            "# @dms expires=2027-01-01\n" +
            "# human comment in between\n" +
            "SEPARATED_BY_COMMENT=v2\n" +
            "# @dms expires=2027-01-01\n" +
            "# @dms expires=2027-02-01\n" +
            "DUPLICATE_META=v3\n";
        File.WriteAllText(fixture.Env, content);
        File.SetUnixFileMode(fixture.Env, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var entries = new BoxSecretFile(fixture.Directory.FullName, transport: null).List().Keys.ToDictionary(k => k.Name);
        Assert.AreEqual(BoxSecretMetadataState.Unannotated, entries["SEPARATED_BY_BLANK"].MetadataState);
        Assert.AreEqual(BoxSecretMetadataState.Unannotated, entries["SEPARATED_BY_COMMENT"].MetadataState);
        Assert.AreEqual(BoxSecretMetadataState.Invalid, entries["DUPLICATE_META"].MetadataState);
    }

    [TestMethod]
    public void LargeBoxAuditAndListPayloadsStayWellUnderEventSizeLimit()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Box is a Linux deployment.");
            return;
        }
        using var fixture = new Fixture();
        var sb = new StringBuilder();
        for (var i = 0; i < 140; i++)
        {
            if (i < 20)
                sb.AppendLine($"# @dms expires=2027-06-{(i % 28) + 1:D2} updated=2026-12-02 note=Service key #{i} renewal at https://console.example.com/keys");
            else
                sb.AppendLine("# @dms expires=never updated=2026-12-02");
            sb.AppendLine($"BOX_SECRET_KEY_{i:D3}=secret-value-{i}");
        }
        File.WriteAllText(fixture.Env, sb.ToString());
        File.SetUnixFileMode(fixture.Env, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var file = new BoxSecretFile(fixture.Directory.FullName, transport: null);
        var listJson = JsonSerializer.Serialize(file.List());
        var auditJson = JsonSerializer.Serialize(file.Audit("BoxForGlobal", DateTimeOffset.UtcNow));
        Assert.IsLessThan(32768, listJson.Length, $"List payload was {listJson.Length} bytes");
        Assert.IsLessThan(32768, auditJson.Length, $"Audit payload was {auditJson.Length} bytes");
        Assert.IsLessThan(8192, auditJson.Length, $"Audit payload should be compact, got {auditJson.Length} bytes");
    }

    [TestMethod]
    public async Task AuditWorkflowHandlesNonBoxAndBoxMachinesGracefully()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Box is a Linux deployment.");
            return;
        }

        // 1. Non-existent root -> HasBoxEnv = false, Succeeded.
        var missingRoot = Path.Combine(Path.GetTempPath(), "dms-non-box-" + Guid.NewGuid().ToString("N"));
        var context = new MachineWorkflowContext(Guid.NewGuid(), null, _ => Task.CompletedTask);
        var missingResult = await new BoxAuditSecretExpiryWorkflow(missingRoot)
            .ExecuteAsync(context, new EmptyInput(), CancellationToken.None);
        Assert.IsFalse(missingResult.HasBoxEnv);
        Assert.IsNull(missingResult.RepositoryName);
        Assert.AreEqual(0, missingResult.TotalKeys);

        // Ensure wire round-trip works under RespectRequiredConstructorParameters = true when RepositoryName is null,
        // and also accepts legacy 1.48.0 agent payloads that omitted RepositoryName entirely.
        var roundTripped = MachineWorkflows.BoxAuditSecretExpiry.ReadResult(
            JsonSerializer.Serialize(missingResult));
        Assert.IsFalse(roundTripped.HasBoxEnv);
        Assert.IsNull(roundTripped.RepositoryName);
        Assert.AreEqual(0, roundTripped.TotalKeys);

        const string legacyNonBoxPayload = """{"HasBoxEnv":false,"ObservedAtUtc":"2026-12-02T01:00:00+00:00","TotalKeys":0,"ConfiguredKeys":0,"NeverExpiresCount":0,"DatedCount":0,"UnannotatedCount":0,"InvalidCount":0,"DatedKeys":[],"UnannotatedKeys":[],"InvalidKeys":[]}""";
        var fromLegacy = MachineWorkflows.BoxAuditSecretExpiry.ReadResult(legacyNonBoxPayload);
        Assert.IsFalse(fromLegacy.HasBoxEnv);
        Assert.IsNull(fromLegacy.RepositoryName);
        Assert.AreEqual(0, fromLegacy.TotalKeys);

        // 2. Box repo without .env.prod -> HasBoxEnv = false, RepositoryName present.
        var root = Directory.CreateTempSubdirectory("dms-box-audit-root-");
        try
        {
            var repo = root.CreateSubdirectory("BoxForGlobal");
            repo.CreateSubdirectory(".git");
            File.WriteAllText(Path.Combine(repo.FullName, "deploy.sh"), "#!/bin/bash\n");
            var noEnv = await new BoxAuditSecretExpiryWorkflow(root.FullName)
                .ExecuteAsync(context, new EmptyInput(), CancellationToken.None);
            Assert.IsFalse(noEnv.HasBoxEnv);
            Assert.AreEqual("BoxForGlobal", noEnv.RepositoryName);

            // 3. Box repo with .env.prod -> full audit result.
            var envPath = Path.Combine(repo.FullName, ".env.prod");
            File.WriteAllText(envPath, "# @dms expires=2026-12-05 updated=2026-12-02 note=Rotate soon\nAPI_TOKEN=secret\nDB_PASS=secret2\n");
            File.SetUnixFileMode(envPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var audited = await new BoxAuditSecretExpiryWorkflow(root.FullName)
                .ExecuteAsync(context, new EmptyInput(), CancellationToken.None);
            Assert.IsTrue(audited.HasBoxEnv);
            Assert.AreEqual("BoxForGlobal", audited.RepositoryName);
            Assert.AreEqual(2, audited.TotalKeys);
            Assert.AreEqual(1, audited.DatedCount);
            Assert.AreEqual(1, audited.UnannotatedCount);
            Assert.AreEqual("API_TOKEN", audited.DatedKeys[0].Name);
            Assert.AreEqual("2026-12-05", audited.DatedKeys[0].ExpiresAt);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task WriteWorkflowsTriggerImmediatePostWriteAuditAfterReleasingLock()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Box is a Linux deployment.");
            return;
        }
        var root = Directory.CreateTempSubdirectory("dms-box-postwrite-audit-");
        try
        {
            var repo = root.CreateSubdirectory("BoxForTest");
            File.WriteAllText(Path.Combine(repo.FullName, "deploy.sh"), "#!/bin/bash\n");
            RunGit(repo.FullName, "init -b master");
            RunGit(repo.FullName, "config user.name Test");
            RunGit(repo.FullName, "config user.email test@example.com");
            RunGit(repo.FullName, "remote add origin https://gitlab.aiursoft.com/aiursoft/BoxForTest.git");
            RunGit(repo.FullName, "add deploy.sh");
            RunGit(repo.FullName, "commit -m init");

            var envPath = Path.Combine(repo.FullName, ".env.prod");
            File.WriteAllText(envPath, "NUGET_KEY=old-val\n");
            File.SetUnixFileMode(envPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            var events = new List<WorkflowEvent>();
            var context = new MachineWorkflowContext(
                Guid.NewGuid(),
                null,
                e => { events.Add(e); return Task.CompletedTask; });

            var metaInput = new BoxSetSecretMetadataInput([BoxSecretMetadataUpdate.Create("NUGET_KEY", "2027-06-01", "Renew on NuGet")]);
            var workflow = new BoxSecretWorkflow<BoxSetSecretMetadataInput, BoxSetSecretMetadataResult>(
                MachineWorkflows.BoxSetSecretMetadata,
                metaInput,
                transport: null,
                (file, _, ct) => file.SetMetadataAsync(metaInput, ct),
                auditAfterWrite: true,
                root: root.FullName);

            var result = await workflow.ExecuteAsync(context, metaInput, CancellationToken.None);
            CollectionAssert.AreEqual(new[] { "NUGET_KEY" }, result.UpdatedKeys.ToArray());

            var auditEvent = events.Single(e => !e.IsTrace && e.Definition == WorkflowNames.BoxAuditSecretExpiry && e.State == RunState.Succeeded);
            var audit = MachineWorkflows.BoxAuditSecretExpiry.ReadResult(auditEvent.Result);
            Assert.IsTrue(audit.HasBoxEnv);
            Assert.AreEqual("BoxForTest", audit.RepositoryName);
            Assert.AreEqual(1, audit.DatedCount);
            Assert.AreEqual(0, audit.UnannotatedCount);
            Assert.AreEqual("2027-06-01", audit.DatedKeys[0].ExpiresAt);
            Assert.AreEqual("Renew on NuGet", audit.DatedKeys[0].Note);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static void RunGit(string workingDirectory, string arguments)
    {
        var start = new System.Diagnostics.ProcessStartInfo("/usr/bin/git", arguments)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var process = System.Diagnostics.Process.Start(start)!;
        process.WaitForExit();
        Assert.AreEqual(0, process.ExitCode, process.StandardError.ReadToEnd());
    }

    [TestMethod]
    public void RelativeDatesAndCliMetadataParsersValidateCorrectly()
    {
        Assert.AreEqual("2027-03-02", BoxSecretMetadataPolicy.NormalizeExpiresAtWithRelative("+90d", FixedToday));
        Assert.AreEqual("2027-12-02", BoxSecretMetadataPolicy.NormalizeExpiresAtWithRelative("+365D", FixedToday));
        Assert.AreEqual("never", BoxSecretMetadataPolicy.NormalizeExpiresAtWithRelative("NEVER", FixedToday));
        Assert.Throws<ArgumentException>(() => BoxSecretMetadataPolicy.NormalizeExpiresAtWithRelative("+0d", FixedToday));
        Assert.Throws<ArgumentException>(() => BoxSecretMetadataPolicy.NormalizeExpiresAtWithRelative("2026-02-30", FixedToday));

        var single = BoxSecretCommand.ParseMetadataUpdates("NUGET_API_KEY", "+90d", "Rotate on NuGet", null, null, FixedToday);
        Assert.HasCount(1, single);
        Assert.AreEqual("2027-03-02", single[0].ExpiresAt);
        Assert.AreEqual("Rotate on NuGet", single[0].Note);

        var pairs = BoxSecretCommand.ParseMetadataUpdates(null, null, null, ["A=+30d", "B=never"], null, FixedToday);
        Assert.HasCount(2, pairs);
        Assert.AreEqual("2027-01-01", pairs[0].ExpiresAt);
        Assert.AreEqual("never", pairs[1].ExpiresAt);

        var tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempFile, """[{"name":"KEY_ONE","expiresAt":"+10d","note":"Batch note"},{"name":"KEY_TWO","expiresAt":"never"}]""");
            var fromFile = BoxSecretCommand.ParseMetadataUpdates(null, null, null, null, tempFile, FixedToday);
            Assert.HasCount(2, fromFile);
            Assert.AreEqual("2026-12-12", fromFile[0].ExpiresAt);
            Assert.AreEqual("Batch note", fromFile[0].Note);
            Assert.AreEqual("never", fromFile[1].ExpiresAt);
        }
        finally
        {
            File.Delete(tempFile);
        }

        Assert.Throws<ArgumentException>(() => BoxSecretCommand.ParseMetadataUpdates("A", "never", null, ["B=never"], null, FixedToday));
        Assert.Throws<ArgumentException>(() => BoxSecretCommand.ParseMetadataUpdates(null, null, null, null, null, FixedToday));
    }

    [TestMethod]
    public async Task RejectsSymlinksAndDuplicateKeysBeforeConsumingTransfer()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Box is a Linux deployment.");
            return;
        }
        using var fixture = new Fixture();
        var other = Path.Combine(fixture.Directory.FullName, "other");
        File.WriteAllText(other, "protected");
        File.CreateSymbolicLink(fixture.Env, other);
        var file = new BoxSecretFile(fixture.Directory.FullName, fixture.Transport);
        await Assert.ThrowsAsync<InvalidOperationException>(() => file.SetAsync(
            BoxSetSecretInput.Create("PG", "never"), Guid.NewGuid(), CancellationToken.None));
        Assert.AreEqual("protected", File.ReadAllText(other));
        Assert.AreEqual(0, fixture.Transport.Consumed);
        File.Delete(fixture.Env);
        File.WriteAllText(fixture.Env, "PG=one\nPG=two\n");
        File.SetUnixFileMode(fixture.Env, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Assert.Throws<InvalidDataException>(() => file.List());
        Assert.AreEqual(0, fixture.Transport.Consumed);
    }

    [TestMethod]
    public async Task GenericFileReadRefusesPrivateBoxConfiguration()
    {
        var agent = new AgentEnvironment(Guid.Empty, "", 0, 0);
        var context = new MachineWorkflowContext(Guid.NewGuid(), null, _ => Task.CompletedTask);
        var input = new TextFileInput("/swarm-vol/BoxForMoog/.env.prod");
        var failure = await Assert.ThrowsAsync<IOException>(() => FilesystemOperations.CatAsync(context,
            input, agent, CancellationToken.None));
        StringAssert.Contains(failure.Message, "Box secret workflows");
        var elevatedFailure = await Assert.ThrowsAsync<IOException>(() => FilesystemOperations.CatAsRootAsync(context,
            input, agent, CancellationToken.None));
        StringAssert.Contains(elevatedFailure.Message, "Box secret workflows");

        var tailFailure = await Assert.ThrowsAsync<IOException>(() => FilesystemOperations.TailAsync(context,
            input, agent, CancellationToken.None));
        StringAssert.Contains(tailFailure.Message, "Box secret workflows");
        var tailAsRootFailure = await Assert.ThrowsAsync<IOException>(() => FilesystemOperations.TailAsRootAsync(context,
            input, agent, CancellationToken.None));
        StringAssert.Contains(tailAsRootFailure.Message, "Box secret workflows");

        var exportInput = new ExportPathInput("/swarm-vol/BoxForMoog/.env.prod");
        var exportFailure = await Assert.ThrowsAsync<IOException>(() => FilesystemOperations.ExportAsync(context,
            exportInput, agent, CancellationToken.None));
        StringAssert.Contains(exportFailure.Message, "Box secret workflows");
        var dlFailure = await Assert.ThrowsAsync<IOException>(() => FilesystemOperations.DownloadAsync(context,
            exportInput, agent, CancellationToken.None));
        StringAssert.Contains(dlFailure.Message, "Box secret workflows");
        var dlAsRootFailure = await Assert.ThrowsAsync<IOException>(() => FilesystemOperations.DownloadAsRootAsync(context,
            exportInput, agent, CancellationToken.None));
        StringAssert.Contains(dlAsRootFailure.Message, "Box secret workflows");
    }

    private sealed class Fixture : IDisposable
    {
        public DirectoryInfo Directory { get; } = System.IO.Directory.CreateTempSubdirectory("dms-box-secret-test-");
        public string Env => Path.Combine(Directory.FullName, ".env.prod");
        public Transfer Transport { get; } = new();
        public Fixture() => Directory.CreateSubdirectory(".git");
        public void Dispose() => Directory.Delete(recursive: true);
    }

    private sealed class Transfer : IBoxSecretTransport
    {
        public string Value { get; set; } = "fixture";
        public string? Published { get; private set; }
        public int Consumed { get; private set; }
        public string Fingerprint(string name, string value) => "0123456789abcdef";
        public Task<string> TakeSetValueAsync(Guid workflowId, CancellationToken token)
        {
            Consumed++;
            return Task.FromResult(Value);
        }

        public Task PublishRawValueAsync(Guid workflowId, string value, CancellationToken token)
        {
            Published = value;
            return Task.CompletedTask;
        }
    }
}
