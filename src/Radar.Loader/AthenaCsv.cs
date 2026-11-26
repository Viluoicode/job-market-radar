using System.Text;

namespace Radar.Loader;

/// <summary>
/// Reads the CSV file Athena writes for a query: a header row, every value in double quotes with
/// quotes doubled inside, and SQL NULL as an empty unquoted field. Quoted values may span lines.
/// </summary>
public static class AthenaCsv
{
    public static QueryResult Parse(string text)
    {
        var records = new List<string?[]>();
        var fields = new List<string?>();
        var value = new StringBuilder();
        bool quoted = false, inQuotes = false, any = false;

        void EndField()
        {
            fields.Add(quoted || value.Length > 0 ? value.ToString() : null);
            value.Clear();
            quoted = false;
        }

        void EndRecord()
        {
            EndField();
            records.Add(fields.ToArray());
            fields.Clear();
            any = false;
        }

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inQuotes)
            {
                if (c != '"') value.Append(c);
                else if (i + 1 < text.Length && text[i + 1] == '"') { value.Append('"'); i++; }
                else inQuotes = false;
                continue;
            }
            switch (c)
            {
                case '"':
                    inQuotes = quoted = any = true;
                    break;
                case ',':
                    EndField();
                    any = true;
                    break;
                case '\r':
                    break;
                case '\n':
                    EndRecord();
                    break;
                default:
                    value.Append(c);
                    any = true;
                    break;
            }
        }
        if (inQuotes) throw new FormatException("Unterminated quoted value in Athena CSV");
        if (any || fields.Count > 0) EndRecord();
        if (records.Count == 0) return new QueryResult([], []);
        var header = records[0].Select(h => h ?? "").ToList();
        return new QueryResult(header, records.Skip(1).ToList());
    }
}
