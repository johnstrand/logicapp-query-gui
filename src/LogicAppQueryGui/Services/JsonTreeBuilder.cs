using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;

namespace LogicAppQueryGui.Services;

public enum JsonNodeKind
{
    Object,
    Array,
    String,
    Number,
    Boolean,
    Null,
    RawText
}

/// <summary>Represents a node in the interactive JSON tree inspector.</summary>
public sealed partial class JsonTreeNode : ObservableObject
{
    public string Key { get; init; } = string.Empty;
    public string ValuePreview { get; init; } = string.Empty;
    public string FullValue { get; init; } = string.Empty;
    public string JsonPath { get; init; } = "$";
    public JsonNodeKind Kind { get; init; }
    public bool ContainsMatch { get; init; }
    public IReadOnlyList<JsonTreeNode> Children { get; init; } = [];

    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    public bool HasChildren => Children.Count > 0;
}

/// <summary>Parses single or concatenated JSON documents into a collapsible tree with search-match awareness.</summary>
public static class JsonTreeBuilder
{
    static readonly JsonReaderOptions ReaderOptions = new()
    {
        AllowMultipleValues = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    static readonly JsonSerializerOptions PrettyOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static IReadOnlyList<JsonTreeNode> Build(string? content, string? searchTerm = null, bool matchCase = false)
    {
        if (string.IsNullOrWhiteSpace(content))
            return [];

        var comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var term = string.IsNullOrEmpty(searchTerm) ? null : searchTerm;

        try
        {
            var bytes = Encoding.UTF8.GetBytes(content);
            var docs = new List<JsonDocument>();
            var offset = 0;

            while (offset < bytes.Length)
            {
                var reader = new Utf8JsonReader(bytes.AsSpan(offset), ReaderOptions);
                if (!reader.Read())
                    break;

                docs.Add(JsonDocument.ParseValue(ref reader));
                offset += (int)reader.BytesConsumed;
            }

            if (docs.Count == 0)
                return [BuildRawNode(content, term, comparison)];

            try
            {
                if (docs.Count == 1)
                {
                    var root = docs[0].RootElement;
                    if (root.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    {
                        var rootNode = BuildElementNode("$", "$", root, depth: 0, term, comparison);
                        return rootNode.Children.Count > 0 ? rootNode.Children : [rootNode];
                    }

                    return [BuildElementNode("value", "$", root, depth: 0, term, comparison)];
                }

                var result = new List<JsonTreeNode>(docs.Count);
                for (var i = 0; i < docs.Count; i++)
                {
                    var key = $"Document {i + 1}";
                    result.Add(BuildElementNode(key, $"$[{i}]", docs[i].RootElement, depth: 0, term, comparison));
                }
                return result;
            }
            finally
            {
                foreach (var d in docs)
                    d.Dispose();
            }
        }
        catch (JsonException)
        {
            return [BuildRawNode(content, term, comparison)];
        }
    }

    public static void SetExpandedRecursive(IEnumerable<JsonTreeNode> nodes, bool expanded)
    {
        foreach (var node in nodes)
        {
            if (node.HasChildren)
                node.IsExpanded = expanded;
            if (node.Children.Count > 0)
                SetExpandedRecursive(node.Children, expanded);
        }
    }

    private static JsonTreeNode BuildRawNode(string content, string? term, StringComparison comparison)
    {
        var matches = term is not null && content.Contains(term, comparison);
        var preview = content.ReplaceLineEndings(" ");
        if (preview.Length > 200)
            preview = preview[..200] + "...";

        return new JsonTreeNode
        {
            Key = "Text",
            ValuePreview = preview,
            FullValue = content,
            JsonPath = "$",
            Kind = JsonNodeKind.RawText,
            ContainsMatch = matches,
            IsExpanded = false
        };
    }

    private static JsonTreeNode BuildElementNode(
        string key,
        string path,
        JsonElement element,
        int depth,
        string? term,
        StringComparison comparison)
    {
        var keyMatches = term is not null && key.Contains(term, comparison);

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var children = new List<JsonTreeNode>();
                var anyChildMatch = false;
                foreach (var prop in element.EnumerateObject())
                {
                    var childPath = $"{path}.{prop.Name}";
                    var child = BuildElementNode(prop.Name, childPath, prop.Value, depth + 1, term, comparison);
                    if (child.ContainsMatch)
                        anyChildMatch = true;
                    children.Add(child);
                }

                var containsMatch = keyMatches || anyChildMatch;
                var isHeaders = key.Equals("headers", StringComparison.OrdinalIgnoreCase);
                var expand = anyChildMatch || (!isHeaders && depth < 2);

                return new JsonTreeNode
                {
                    Key = key,
                    ValuePreview = $"{{ {children.Count} {(children.Count == 1 ? "property" : "properties")} }}",
                    FullValue = JsonSerializer.Serialize(element, PrettyOptions),
                    JsonPath = path,
                    Kind = JsonNodeKind.Object,
                    ContainsMatch = containsMatch,
                    IsExpanded = expand,
                    Children = children
                };
            }

            case JsonValueKind.Array:
            {
                var children = new List<JsonTreeNode>();
                var anyChildMatch = false;
                var idx = 0;
                foreach (var item in element.EnumerateArray())
                {
                    var child = BuildElementNode($"[{idx}]", $"{path}[{idx}]", item, depth + 1, term, comparison);
                    if (child.ContainsMatch)
                        anyChildMatch = true;
                    children.Add(child);
                    idx++;
                }

                var containsMatch = keyMatches || anyChildMatch;
                var expand = anyChildMatch || depth < 2;

                return new JsonTreeNode
                {
                    Key = key,
                    ValuePreview = $"[ {children.Count} {(children.Count == 1 ? "item" : "items")} ]",
                    FullValue = JsonSerializer.Serialize(element, PrettyOptions),
                    JsonPath = path,
                    Kind = JsonNodeKind.Array,
                    ContainsMatch = containsMatch,
                    IsExpanded = expand,
                    Children = children
                };
            }

            case JsonValueKind.String:
            {
                var str = element.GetString() ?? string.Empty;
                var valueMatches = term is not null && str.Contains(term, comparison);
                var singleLine = str.ReplaceLineEndings(" ");
                var preview = singleLine.Length > 180 ? $"\"{singleLine[..180]}...\"" : $"\"{singleLine}\"";
                return new JsonTreeNode
                {
                    Key = key,
                    ValuePreview = preview,
                    FullValue = str,
                    JsonPath = path,
                    Kind = JsonNodeKind.String,
                    ContainsMatch = keyMatches || valueMatches
                };
            }

            case JsonValueKind.Number:
            {
                var raw = element.GetRawText();
                var valueMatches = term is not null && raw.Contains(term, comparison);
                return new JsonTreeNode
                {
                    Key = key,
                    ValuePreview = raw,
                    FullValue = raw,
                    JsonPath = path,
                    Kind = JsonNodeKind.Number,
                    ContainsMatch = keyMatches || valueMatches
                };
            }

            case JsonValueKind.True:
            case JsonValueKind.False:
            {
                var raw = element.ValueKind == JsonValueKind.True ? "true" : "false";
                var valueMatches = term is not null && raw.Contains(term, comparison);
                return new JsonTreeNode
                {
                    Key = key,
                    ValuePreview = raw,
                    FullValue = raw,
                    JsonPath = path,
                    Kind = JsonNodeKind.Boolean,
                    ContainsMatch = keyMatches || valueMatches
                };
            }

            default:
            {
                var raw = element.ValueKind == JsonValueKind.Null ? "null" : element.GetRawText();
                var valueMatches = term is not null && raw.Contains(term, comparison);
                return new JsonTreeNode
                {
                    Key = key,
                    ValuePreview = raw,
                    FullValue = raw,
                    JsonPath = path,
                    Kind = JsonNodeKind.Null,
                    ContainsMatch = keyMatches || valueMatches
                };
            }
        }
    }
}
