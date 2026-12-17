using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace LogicAppQueryGui.Services;

public static class ContentFormatter
{
    static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    static readonly JsonReaderOptions ReaderOptions = new()
    {
        AllowMultipleValues = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    /// <summary>
    /// Run content is a newline-separated concatenation of JSON documents (trigger outputs, action inputs/outputs).
    /// Pretty-prints every document; returns the original text if any part is not valid JSON.
    /// </summary>
    public static string PrettyPrint(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return content;

        try
        {
            var bytes = Encoding.UTF8.GetBytes(content);
            var sb = new StringBuilder(content.Length * 2);
            var offset = 0;
            while (offset < bytes.Length)
            {
                var reader = new Utf8JsonReader(bytes.AsSpan(offset), ReaderOptions);
                if (!reader.Read())
                    break;

                using var doc = JsonDocument.ParseValue(ref reader);
                offset += (int)reader.BytesConsumed;

                using var ms = new MemoryStream();
                using (var writer = new Utf8JsonWriter(ms, WriterOptions))
                    doc.WriteTo(writer);

                if (sb.Length > 0)
                    sb.Append(Environment.NewLine).Append(Environment.NewLine);
                sb.Append(Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length));
            }

            return sb.ToString();
        }
        catch (JsonException)
        {
            return content;
        }
    }
}
