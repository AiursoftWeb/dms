using System.Text.Json;
using Aiursoft.DMS.Client;
using Aiursoft.DMS.Contracts;
using Newtonsoft.Json.Linq;

namespace Aiursoft.DMS.Tests;

[TestClass]
public class CsvOutputTests
{
    [TestMethod]
    public void WriteResultEmptyJArrayDoesNotReflectJTokenProperties()
    {
        using var output = new StringWriter();
        var emptyClickHouseRows = JToken.Parse("[]");

        DmsOutputWriter.WriteResult(output, emptyClickHouseRows, OutputFormat.Csv, color: false, width: 120);

        Assert.AreEqual(string.Empty, output.ToString());
    }

    [TestMethod]
    public void WriteResultEmptyJsonElementArrayDoesNotReflectProperties()
    {
        using var output = new StringWriter();
        var emptyElement = JsonSerializer.SerializeToElement(Array.Empty<JsonElement>());

        DmsOutputWriter.WriteResult(output, emptyElement, OutputFormat.Csv, color: false, width: 120);

        Assert.AreEqual(string.Empty, output.ToString());
    }

    [TestMethod]
    public void WriteResultEmptyScalarListDoesNotReflectStringProperties()
    {
        using var output = new StringWriter();

        DmsOutputWriter.WriteResult(output, new List<string>(), OutputFormat.Csv, color: false, width: 120);

        Assert.AreEqual(string.Empty, output.ToString());
    }

    [TestMethod]
    public void WriteResultEmptyTypedDtoCollectionPreservesDtoPropertyHeaders()
    {
        using var output = new StringWriter();

        DmsOutputWriter.WriteResult(output, new List<MachineSummary>(), OutputFormat.Csv, color: false, width: 120);

        Assert.AreEqual("AgentVersion,Disabled,Id,LastSeen,Name\r\n", output.ToString());
    }

    [TestMethod]
    public void WriteResultNonEmptyJArrayWritesOrderedColumnsAndRows()
    {
        using var output = new StringWriter();
        var rows = JToken.Parse("""[{"Host":"proart","Count":3}]""");

        DmsOutputWriter.WriteResult(output, rows, OutputFormat.Csv, color: false, width: 120);

        Assert.AreEqual("Count,Host\r\n3,proart\r\n", output.ToString());
    }
}
