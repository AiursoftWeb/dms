using System.CommandLine;
using Aiursoft.DMS.Contracts;

namespace Aiursoft.DMS.Client;

public static partial class DmsCommandApp
{
    private static Group MailcowCommands() =>
        new("mailcow", "Inspect and manage Mailcow mailbox folders, Sieve rules, and senders.",
        [
            NewMailcowSieveGetCommand(),
            NewMailcowInspectSenderCommand(),
            NewMailcowMarkAsJunkCommand(),
            NewMailcowUnmarkJunkCommand(),
            NewMailcowFolderRuleCommand()
        ]);

    private static Option<string> MailcowMailboxOption() => new("--mailbox")
    {
        Required = true,
        Description = "Target Mailcow mailbox address, such as user@example.com."
    };

    private static Option<string?> MailcowContainerOption() => new("--container")
    {
        DefaultValueFactory = _ => null,
        Description = "Optional full 64-character Mailcow Dovecot container ID. Auto-discovered when omitted."
    };

    private static Option<string?> MailcowExpectedSha256Option() => new("--expected-sha256")
    {
        DefaultValueFactory = _ => null,
        Description = "Optional 64-character SHA-256 of the current Sieve script for optimistic concurrency checking."
    };

    private static ActionCommand NewMailcowSieveGetCommand()
    {
        var mailbox = MailcowMailboxOption();
        var script = new Option<string?>("--script")
        {
            DefaultValueFactory = _ => null,
            Description = "Optional Sieve script name to read. Defaults to the active script (or sogo)."
        };
        var container = MailcowContainerOption();
        return StandardCommand("sieve-get",
            "Read a Mailcow mailbox's folder list, Sieve scripts, active script SHA-256, and sender-rule summary.",
            OperationsWorkflows.MailcowSieveGet,
            p => new MailcowSieveGetInput(
                p.GetValue(mailbox)!,
                p.GetValue(script),
                p.GetValue(container)),
            mailbox,
            script,
            container);
    }

    private static ActionCommand NewMailcowInspectSenderCommand()
    {
        var mailbox = MailcowMailboxOption();
        var sender = new Option<string>("--sender")
        {
            Required = true,
            Description = "Sender email address or domain fragment to search for."
        };
        var folder = new Option<string?>("--folder")
        {
            DefaultValueFactory = _ => null,
            Description = "Optional folder scope (such as INBOX or Trash). Searches all folders when omitted."
        };
        var limit = new Option<int>("--limit")
        {
            DefaultValueFactory = _ => 10,
            Description = "Maximum number of recent matching messages to inspect, from 1 to 20 (default 10)."
        };
        var noLinks = new Option<bool>("--no-links")
        {
            DefaultValueFactory = _ => false,
            Description = "Skip extracting sanitized link targets from message bodies."
        };
        var container = MailcowContainerOption();
        return StandardCommand("inspect-sender",
            "Inspect headers, SPF/DKIM/DMARC authentication results, folder counts, and sanitized links for a sender without fetching external URLs.",
            OperationsWorkflows.MailcowInspectSender,
            p => new MailcowInspectSenderInput(
                p.GetValue(mailbox)!,
                p.GetValue(sender)!,
                p.GetValue(folder),
                p.GetValue(limit),
                !p.GetValue(noLinks),
                p.GetValue(container)),
            mailbox,
            sender,
            folder,
            limit,
            noLinks,
            container);
    }

    private static ActionCommand NewMailcowMarkAsJunkCommand()
    {
        var mailbox = MailcowMailboxOption();
        var senders = new Option<string[]>("--sender")
        {
            Required = true,
            AllowMultipleArgumentsPerToken = true,
            Description = "Exact sender email address to block/archive (repeatable, 1 to 50)."
        };
        var folder = new Option<string>("--folder")
        {
            DefaultValueFactory = _ => MailcowValidation.DefaultJunkFolder,
            Description = $"Target folder for the Sieve rule and moved messages (default: {MailcowValidation.DefaultJunkFolder})."
        };
        var sourceFolder = new Option<string>("--source-folder")
        {
            DefaultValueFactory = _ => MailcowValidation.DefaultInboxFolder,
            Description = $"Source folder to move existing matching messages from (default: {MailcowValidation.DefaultInboxFolder})."
        };
        var noMove = new Option<bool>("--no-move")
        {
            DefaultValueFactory = _ => false,
            Description = "Only update the Sieve rule; do not move existing messages from --source-folder."
        };
        var createFolder = new Option<bool>("--create-folder")
        {
            DefaultValueFactory = _ => false,
            Description = "Create and subscribe --folder if it does not already exist."
        };
        var script = new Option<string>("--script")
        {
            DefaultValueFactory = _ => MailcowValidation.DefaultSieveScript,
            Description = $"Sieve script name to update and activate (default: {MailcowValidation.DefaultSieveScript})."
        };
        var expectedSha256 = MailcowExpectedSha256Option();
        var container = MailcowContainerOption();

        var command = StandardCommand("mark-as-junk",
            "Add exact sender address(es) to a Mailcow Sieve archive/junk rule, validate with sievec/sieve-test, and move matching messages.",
            OperationsWorkflows.MailcowMarkAsJunk,
            p => new MailcowMarkAsJunkInput(
                p.GetValue(mailbox)!,
                p.GetValue(senders)!,
                p.GetValue(folder)!,
                p.GetValue(sourceFolder)!,
                !p.GetValue(noMove),
                p.GetValue(createFolder),
                p.GetValue(script)!,
                p.GetValue(expectedSha256),
                p.GetValue(container)),
            mailbox,
            senders,
            folder,
            sourceFolder,
            noMove,
            createFolder,
            script,
            expectedSha256,
            container);
        command.CommandAliases = ["block-sender"];
        return command;
    }

    private static ActionCommand NewMailcowUnmarkJunkCommand()
    {
        var mailbox = MailcowMailboxOption();
        var senders = new Option<string[]>("--sender")
        {
            Required = true,
            AllowMultipleArgumentsPerToken = true,
            Description = "Exact sender email address to remove from the Sieve rule (repeatable, 1 to 50)."
        };
        var folder = new Option<string>("--folder")
        {
            DefaultValueFactory = _ => MailcowValidation.DefaultJunkFolder,
            Description = $"Folder targeted by the Sieve rule to edit (default: {MailcowValidation.DefaultJunkFolder})."
        };
        var restoreFolder = new Option<string>("--restore-folder")
        {
            DefaultValueFactory = _ => MailcowValidation.DefaultInboxFolder,
            Description = $"Destination folder when --move-back is enabled (default: {MailcowValidation.DefaultInboxFolder})."
        };
        var moveBack = new Option<bool>("--move-back")
        {
            DefaultValueFactory = _ => false,
            Description = "Also move existing exact-matching messages from --folder back to --restore-folder."
        };
        var script = new Option<string>("--script")
        {
            DefaultValueFactory = _ => MailcowValidation.DefaultSieveScript,
            Description = $"Sieve script name to update and activate (default: {MailcowValidation.DefaultSieveScript})."
        };
        var expectedSha256 = MailcowExpectedSha256Option();
        var container = MailcowContainerOption();

        var command = StandardCommand("unmark-junk",
            "Remove exact sender address(es) from a Mailcow Sieve archive/junk rule, validate with sievec/sieve-test, and optionally move messages back.",
            OperationsWorkflows.MailcowUnmarkJunk,
            p => new MailcowUnmarkJunkInput(
                p.GetValue(mailbox)!,
                p.GetValue(senders)!,
                p.GetValue(folder)!,
                p.GetValue(restoreFolder)!,
                p.GetValue(moveBack),
                p.GetValue(script)!,
                p.GetValue(expectedSha256),
                p.GetValue(container)),
            mailbox,
            senders,
            folder,
            restoreFolder,
            moveBack,
            script,
            expectedSha256,
            container);
        command.CommandAliases = ["unblock-sender"];
        return command;
    }

    private static ActionCommand NewMailcowFolderRuleCommand()
    {
        var mailbox = MailcowMailboxOption();
        var folder = new Option<string>("--folder")
        {
            Required = true,
            Description = "Target destination folder, such as INBOX/Lockbox."
        };
        var from = new Option<string[]?>("--from")
        {
            AllowMultipleArgumentsPerToken = true,
            Description = "Optional exact sender email address(es) to match (repeatable, 1 to 50)."
        };
        var subjectContains = new Option<string[]?>("--subject-contains")
        {
            AllowMultipleArgumentsPerToken = true,
            Description = "Optional subject substring(s) matched with Sieve :contains (repeatable, 1 to 20)."
        };
        var noCreateFolder = new Option<bool>("--no-create-folder")
        {
            DefaultValueFactory = _ => false,
            Description = "Fail if --folder does not already exist instead of creating and subscribing it."
        };
        var noMove = new Option<bool>("--no-move")
        {
            DefaultValueFactory = _ => false,
            Description = "Only upsert the Sieve rule; do not move existing matching messages from --source-folder."
        };
        var sourceFolder = new Option<string>("--source-folder")
        {
            DefaultValueFactory = _ => MailcowValidation.DefaultInboxFolder,
            Description = $"Source folder to archive existing matching messages from (default: {MailcowValidation.DefaultInboxFolder})."
        };
        var script = new Option<string>("--script")
        {
            DefaultValueFactory = _ => MailcowValidation.DefaultSieveScript,
            Description = $"Sieve script name to update and activate (default: {MailcowValidation.DefaultSieveScript})."
        };
        var expectedSha256 = MailcowExpectedSha256Option();
        var container = MailcowContainerOption();

        return StandardCommand("folder-rule",
            "Create/subscribe a folder, upsert a managed from/subject Sieve routing rule validated with sievec/sieve-test, and archive matching messages.",
            OperationsWorkflows.MailcowFolderRule,
            p => new MailcowFolderRuleInput(
                p.GetValue(mailbox)!,
                p.GetValue(folder)!,
                p.GetValue(from),
                p.GetValue(subjectContains),
                !p.GetValue(noCreateFolder),
                !p.GetValue(noMove),
                p.GetValue(sourceFolder)!,
                p.GetValue(script)!,
                p.GetValue(expectedSha256),
                p.GetValue(container)),
            mailbox,
            folder,
            from,
            subjectContains,
            noCreateFolder,
            noMove,
            sourceFolder,
            script,
            expectedSha256,
            container);
    }
}
