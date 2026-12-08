using System.Text.RegularExpressions;

namespace Aiursoft.DMS.Contracts;

public static partial class MailcowValidation
{
    public const string DefaultJunkFolder = "INBOX/From annoying person";
    public const string DefaultInboxFolder = "INBOX";
    public const string DefaultSieveScript = "sogo";
    public const int MaximumSenders = 50;
    public const int MaximumSubjectFilters = 20;

    public static void EmailAddress(string? value, string fieldName)
    {
        if (string.IsNullOrEmpty(value) || value.Length is < 3 or > 254 || value.StartsWith('-') ||
            !StrictEmail().IsMatch(value))
            throw new ArgumentException($"{fieldName} must be a valid email address.");
    }

    public static void SenderFilter(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 254 || value.StartsWith('-') ||
            !SenderToken().IsMatch(value))
            throw new ArgumentException("Sender filter must be an email address or domain fragment without whitespace or control characters.");
    }

    public static void FolderName(string? value, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 200 ||
            value != value.Trim() || value.StartsWith('-') ||
            value.StartsWith('/') || value.EndsWith('/') ||
            value.Contains("//", StringComparison.Ordinal) ||
            value.Contains("..", StringComparison.Ordinal) ||
            value.Any(c => char.IsControl(c) || c is '*' or '%' or '"' or '\\'))
            throw new ArgumentException($"{fieldName} must be a valid Mailcow mailbox folder name such as INBOX or INBOX/From annoying person.");
    }

    public static void ScriptName(string? value)
    {
        if (string.IsNullOrEmpty(value) || !SieveScript().IsMatch(value))
            throw new ArgumentException("Script name must contain 1 to 64 ASCII letters, digits, dots, underscores, or hyphens.");
    }

    public static void OptionalSha256(string? value)
    {
        if (value == null) return;
        if (!Sha256Hex().IsMatch(value))
            throw new ArgumentException("Expected SHA-256 must be a 64-character hexadecimal string.");
    }

    public static void OptionalContainer(string? value)
    {
        if (value != null) new DockerContainerInput(value).Validate();
    }

    public static void SenderList(string[]? senders, string fieldName)
    {
        if (senders == null || senders.Length is < 1 or > MaximumSenders)
            throw new ArgumentException($"Specify between 1 and {MaximumSenders} {fieldName} email addresses.");
        foreach (var sender in senders)
            EmailAddress(sender, fieldName);
    }

    public static void SubjectFilter(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 200 || value.Any(char.IsControl))
            throw new ArgumentException("Each subject filter must contain 1 to 200 non-control characters.");
    }

    [GeneratedRegex(@"\A[a-zA-Z0-9.!#$%&'*+/=?^_`{|}~-]{1,64}@[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?(?:\.[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?)+\z")]
    private static partial Regex StrictEmail();

    [GeneratedRegex(@"\A[a-zA-Z0-9._%+@:-]{1,254}\z")]
    private static partial Regex SenderToken();

    [GeneratedRegex(@"\A[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}\z")]
    private static partial Regex SieveScript();

    [GeneratedRegex(@"\A[0-9a-fA-F]{64}\z")]
    private static partial Regex Sha256Hex();
}

public sealed record MailcowSieveGetInput(
    string Mailbox,
    string? Script = null,
    string? Container = null) : IOperationInput
{
    public void Validate()
    {
        MailcowValidation.EmailAddress(Mailbox, "Mailbox");
        if (Script != null) MailcowValidation.ScriptName(Script);
        MailcowValidation.OptionalContainer(Container);
    }
}

public sealed record MailcowInspectSenderInput(
    string Mailbox,
    string Sender,
    string? Folder = null,
    int Limit = 10,
    bool IncludeLinks = true,
    string? Container = null) : IOperationInput
{
    public void Validate()
    {
        MailcowValidation.EmailAddress(Mailbox, "Mailbox");
        MailcowValidation.SenderFilter(Sender);
        if (Folder != null) MailcowValidation.FolderName(Folder, "Folder");
        if (Limit is < 1 or > 20)
            throw new ArgumentException("Limit must be between 1 and 20 messages.");
        MailcowValidation.OptionalContainer(Container);
    }
}

public sealed record MailcowMarkAsJunkInput(
    string Mailbox,
    string[] Senders,
    string Folder = MailcowValidation.DefaultJunkFolder,
    string SourceFolder = MailcowValidation.DefaultInboxFolder,
    bool MoveExisting = true,
    bool CreateFolder = false,
    string Script = MailcowValidation.DefaultSieveScript,
    string? ExpectedSha256 = null,
    string? Container = null) : IOperationInput
{
    public void Validate()
    {
        MailcowValidation.EmailAddress(Mailbox, "Mailbox");
        MailcowValidation.SenderList(Senders, "sender");
        MailcowValidation.FolderName(Folder, "Folder");
        MailcowValidation.FolderName(SourceFolder, "SourceFolder");
        if (MoveExisting && string.Equals(Folder, SourceFolder, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Folder and SourceFolder must be different when MoveExisting is enabled.");
        MailcowValidation.ScriptName(Script);
        MailcowValidation.OptionalSha256(ExpectedSha256);
        MailcowValidation.OptionalContainer(Container);
    }
}

public sealed record MailcowUnmarkJunkInput(
    string Mailbox,
    string[] Senders,
    string Folder = MailcowValidation.DefaultJunkFolder,
    string RestoreFolder = MailcowValidation.DefaultInboxFolder,
    bool MoveBack = false,
    string Script = MailcowValidation.DefaultSieveScript,
    string? ExpectedSha256 = null,
    string? Container = null) : IOperationInput
{
    public void Validate()
    {
        MailcowValidation.EmailAddress(Mailbox, "Mailbox");
        MailcowValidation.SenderList(Senders, "sender");
        MailcowValidation.FolderName(Folder, "Folder");
        MailcowValidation.FolderName(RestoreFolder, "RestoreFolder");
        if (MoveBack && string.Equals(Folder, RestoreFolder, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Folder and RestoreFolder must be different when MoveBack is enabled.");
        MailcowValidation.ScriptName(Script);
        MailcowValidation.OptionalSha256(ExpectedSha256);
        MailcowValidation.OptionalContainer(Container);
    }
}

public sealed record MailcowFolderRuleInput(
    string Mailbox,
    string Folder,
    string[]? From = null,
    string[]? SubjectContains = null,
    bool CreateFolder = true,
    bool MoveExisting = true,
    string SourceFolder = MailcowValidation.DefaultInboxFolder,
    string Script = MailcowValidation.DefaultSieveScript,
    string? ExpectedSha256 = null,
    string? Container = null) : IOperationInput
{
    public void Validate()
    {
        MailcowValidation.EmailAddress(Mailbox, "Mailbox");
        MailcowValidation.FolderName(Folder, "Folder");
        MailcowValidation.FolderName(SourceFolder, "SourceFolder");
        var hasFrom = From is { Length: > 0 };
        var hasSubject = SubjectContains is { Length: > 0 };
        if (!hasFrom && !hasSubject)
            throw new ArgumentException("Specify at least one --from sender address or --subject-contains filter.");
        if (From != null && From.Length > 0)
            MailcowValidation.SenderList(From, "from");
        if (SubjectContains != null && SubjectContains.Length > 0)
        {
            if (SubjectContains.Length > MailcowValidation.MaximumSubjectFilters)
                throw new ArgumentException($"Specify at most {MailcowValidation.MaximumSubjectFilters} subject filters.");
            foreach (var filter in SubjectContains)
                MailcowValidation.SubjectFilter(filter);
        }
        if (MoveExisting && string.Equals(Folder, SourceFolder, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Folder and SourceFolder must be different when MoveExisting is enabled.");
        MailcowValidation.ScriptName(Script);
        MailcowValidation.OptionalSha256(ExpectedSha256);
        MailcowValidation.OptionalContainer(Container);
    }
}
