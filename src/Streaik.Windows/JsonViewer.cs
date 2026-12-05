using System.Text.Json;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Streaik.Windows;

/// <summary>A bounded, lazy JSON inspector for tool values and request context.</summary>
internal sealed class JsonViewer : UserControl
{
    private const int MaxDepth = 24, MaxChildren = 100, MaxNodes = 2_000;
    private readonly Dictionary<TreeViewNode, (JsonElement Value, int Depth)> _unexpanded = [];
    private int _nodes = 1;

    public JsonViewer(JsonElement value, string label)
    {
        var tree = new TreeView { SelectionMode = TreeViewSelectionMode.None, MaxHeight = 360 };
        AutomationProperties.SetName(tree, label);
        tree.Expanding += (_, args) => Populate(args.Node);
        var root = CreateNode("", value, 0);
        tree.RootNodes.Add(root);
        Populate(root);
        root.IsExpanded = root.Children.Count > 0;
        Content = tree;
    }

    public static Control ForValue(JsonElement value, string label)
    {
        if (value.ValueKind is JsonValueKind.Object or JsonValueKind.Array) return new JsonViewer(value, label);
        if (value.ValueKind == JsonValueKind.String) return ForText(value.GetString()!, label);
        return PlainText(value.ValueKind == JsonValueKind.Undefined ? "No data." : value.GetRawText(), label);
    }

    public static Control ForText(string value, string label)
    {
        if (value.AsSpan().TrimStart() is ['{' or '[', ..])
        {
            try { using var doc = JsonDocument.Parse(value); return new JsonViewer(doc.RootElement.Clone(), label); }
            catch (JsonException) { /* Preserve non-JSON strings as selectable text. */ }
        }
        return PlainText(value, label);
    }

    internal static TextBox PlainText(string text, string label)
    {
        const int limit = 64 * 1024;
        var body = new TextBox
        {
            Text = text.Length > limit ? text[..limit] + "\n… Preview shortened" : text,
            IsReadOnly = true, AcceptsReturn = true, TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"), MaxHeight = 360
        };
        AutomationProperties.SetName(body, label);
        return body;
    }

    private TreeViewNode CreateNode(string key, JsonElement value, int depth)
    {
        var container = value.ValueKind is JsonValueKind.Object or JsonValueKind.Array;
        var hasChildren = value.ValueKind switch
        {
            JsonValueKind.Array => value.GetArrayLength() > 0,
            JsonValueKind.Object => value.EnumerateObject().MoveNext(),
            _ => false
        };
        var preview = value.ValueKind switch
        {
            JsonValueKind.Array => $"[{value.GetArrayLength()}]",
            JsonValueKind.Object => hasChildren ? "{…}" : "{}",
            _ => Shorten(value.GetRawText(), 280)
        };
        if (container && depth >= MaxDepth && hasChildren) preview += " (depth limit)";
        var node = new TreeViewNode
        {
            Content = Shorten(key, 120) + preview,
            HasUnrealizedChildren = hasChildren && depth < MaxDepth
        };
        if (node.HasUnrealizedChildren) _unexpanded[node] = (value, depth);
        return node;
    }

    private void Populate(TreeViewNode node)
    {
        if (!_unexpanded.Remove(node, out var entry)) return;
        foreach (var (label, value) in Children(entry.Value))
        {
            if (node.Children.Count >= MaxChildren || _nodes >= MaxNodes)
            {
                node.Children.Add(new() { Content = "… More entries not shown" });
                break;
            }
            node.Children.Add(CreateNode(label, value, entry.Depth + 1));
            _nodes++;
        }
        node.HasUnrealizedChildren = false;
    }

    private static IEnumerable<(string Label, JsonElement Value)> Children(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
            foreach (var entry in value.EnumerateObject()) yield return (entry.Name + ": ", entry.Value);
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var (index, child) in value.EnumerateArray().Index()) yield return ($"{index}: ", child);
    }

    private static string Shorten(string text, int limit) => text.Length > limit ? text[..limit] + "…" : text;
}
