using System.CommandLine;

namespace Aiursoft.DMS.Client;

internal sealed class DmsEndpointOptions(string description)
{
    internal const string Name = "--dms-server-endpoint";

    internal Option<string?> Option { get; } = new(Name) { Description = description };

    internal string? GetValue(ParseResult context) => context.GetValue(Option);
}
