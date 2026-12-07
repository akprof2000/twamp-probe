using Microsoft.VisualBasic.FileIO;
using SPI.Twamp.Server.Contracts;
using SPI.Twamp.Server.Parser;
using Xunit;

namespace SPI.Twamp.Tests;

public sealed class CsvColumnSeparatorTests
{
    [Theory]
    [InlineData('"')]
    [InlineData('\r')]
    [InlineData('\n')]
    public void ReportWritersRejectReservedColumnSeparators(char separator)
    {
        Assert.False(TwPingParser.TryParseCsvColumnSeparator(separator.ToString(), out _));
        Assert.Throws<ArgumentException>(() => ExportRow.CsvHeader(separator));
        Assert.Throws<ArgumentException>(() => TwPingParser.ToCsvLine(new TwPingStats(), separator, '.'));
    }

    [Theory]
    [InlineData('|', '.')]
    [InlineData('|', '|')]
    [InlineData(',', ',')]
    [InlineData(';', ',')]
    [InlineData('\t', '.')]
    [InlineData('S', '.')]
    public void ReportRowsRoundTripWithTheirColumnSeparator(char columnSeparator, char decimalSeparator)
    {
        string title = $"left{columnSeparator}right";
        const string callLine = "run \"quoted argument\"";
        const string fromHost = "from;local,zone";
        const string errors = "first line\r\nsecond line\nthird line";
        ExportRow row = new()
        {
            Started = "2026-07-22 16:09:05", Title = title, CallLine = callLine,
            FromHost = fromHost, FromPort = 1234, LossPercent = 1.25, Errors = errors
        };
        TwPingStats stats = new()
        {
            Started = new DateTime(2026, 7, 22, 16, 9, 5), Title = title, CallLine = callLine,
            FromHost = fromHost, FromPort = 1234, LossPercent = 1.25, Errors = errors
        };
        string export = ExportRow.CsvHeader(columnSeparator) + Environment.NewLine + row.ToCsvLine(columnSeparator, decimalSeparator);
        string parsedStats = TwPingParser.ToCsv([stats], columnSeparator, decimalSeparator);

        foreach (string report in new[] { export, parsedStats })
        {
            Assert.Contains("\"from;local,zone\"", report);
            using TextFieldParser reader = new(new StringReader(report));
            reader.SetDelimiters(columnSeparator.ToString());
            reader.TrimWhiteSpace = false;
            string[] header = Assert.IsType<string[]>(reader.ReadFields());
            string[] cells = Assert.IsType<string[]>(reader.ReadFields());
            Assert.Equal(TwPingParser.CsvHeader(';').Split(';'), header);
            Assert.Equal(header.Length, cells.Length);
            Assert.True(reader.EndOfData);
            Assert.Equal("22.07.2026 16.09.05", cells[Array.IndexOf(header, "Started")]);
            Assert.Equal(title, cells[Array.IndexOf(header, "Title")]);
            Assert.Equal(callLine, cells[Array.IndexOf(header, "CallLine")]);
            Assert.Equal(fromHost, cells[Array.IndexOf(header, "FromHost")]);
            Assert.Equal("1234", cells[Array.IndexOf(header, "FromPort")]);
            Assert.Equal($"1{decimalSeparator}25", cells[Array.IndexOf(header, "LossPercent")]);
            Assert.Equal(errors, cells[Array.IndexOf(header, "Errors")]);
        }
    }
}
