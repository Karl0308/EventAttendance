using System.Net;
using System.Text;
using Xunit;

namespace EAMS.Tests.Integration.Infrastructure;

/// <summary>
/// Downloads and reads a CSV export for the Live Attendance export tests. The reader is written
/// independently of the writer (as <c>ReportDetailApiTests.ParseCsv</c> is) so a symmetric bug in both
/// cannot agree with itself: quoted fields, doubled quotes, CR/LF inside quotes, every record CRLF-ended.
/// </summary>
internal static class ExportCsv
{
    internal static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

    internal sealed record Download(HttpResponseMessage Response, byte[] Bytes, string Text, List<List<string>> Records)
    {
        internal List<string> Header => Records[0];
        internal List<List<string>> Rows => Records.Skip(1).ToList();
    }

    /// <summary>GETs <paramref name="route"/>, asserts a 200, and parses the body.</summary>
    internal static async Task<Download> GetAsync(HttpClient client, string route)
    {
        var response = await client.GetAsync(route);
        var bytes = await response.Content.ReadAsByteArrayAsync();

        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            $"GET {route} answered {(int)response.StatusCode}: {Encoding.UTF8.GetString(bytes)}");

        Assert.True(bytes.AsSpan().StartsWith(Utf8Bom), $"GET {route} did not start with a UTF-8 BOM.");
        var text = Encoding.UTF8.GetString(bytes, Utf8Bom.Length, bytes.Length - Utf8Bom.Length);
        return new Download(response, bytes, text, Parse(text));
    }

    internal static List<List<string>> Parse(string text)
    {
        var records = new List<List<string>>();
        var record = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else cell.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { record.Add(cell.ToString()); cell.Clear(); }
            else if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
            {
                record.Add(cell.ToString()); cell.Clear();
                records.Add(record); record = [];
                i++;
            }
            else cell.Append(c);
        }

        Assert.False(quoted, "The CSV ends inside an open quote.");
        Assert.True(cell.Length == 0 && record.Count == 0, "The CSV's last record is not terminated by CRLF.");
        return records;
    }
}
