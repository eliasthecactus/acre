using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Acre.Localization;

/// <summary>
/// A localizable message: a resource key and its arguments. Persisted as compact JSON so stored
/// alerts, reasons and diagnostics render in each reader's language rather than the writer's.
/// Arguments may be text, whole numbers, instants, or nested messages.
/// </summary>
public sealed class Msg
{
    private const string Prefix = "{\"k\":";

    public Msg(string key, params object?[]? args)
    {
        Key = key;
        Args = args ?? [];
    }

    public string Key { get; }
    public IReadOnlyList<object?> Args { get; }

    public string Encode() => ToNode().ToJsonString();
    public override string ToString() => Encode();

    public static bool TryDecode(string? value, out Msg? message)
    {
        message = null;
        if (value is null || !value.StartsWith(Prefix, StringComparison.Ordinal))
            return false;
        try { message = FromNode(JsonNode.Parse(value) as JsonObject); }
        catch (JsonException) { message = null; }
        return message is not null;
    }

    private JsonObject ToNode()
    {
        var node = new JsonObject { ["k"] = Key };
        if (Args.Count != 0)
        {
            var args = new JsonArray();
            foreach (var arg in Args)
                args.Add(EncodeArg(arg));
            node["a"] = args;
        }
        return node;
    }

    private static JsonNode? EncodeArg(object? arg) => arg switch
    {
        null => null,
        Msg message => message.ToNode(),
        string text when TryDecode(text, out var nested) => nested!.ToNode(),
        string text => JsonValue.Create(text),
        DateTimeOffset at => new JsonObject { ["t"] = at.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) },
        int or long or short or byte or uint or ushort => JsonValue.Create(Convert.ToInt64(arg, CultureInfo.InvariantCulture)),
        IFormattable value => JsonValue.Create(value.ToString(null, CultureInfo.InvariantCulture)),
        _ => JsonValue.Create(arg.ToString())
    };

    private static Msg? FromNode(JsonObject? node)
    {
        if (node?["k"] is not JsonValue key || !key.TryGetValue<string>(out var name))
            return null;
        var args = new List<object?>();
        if (node["a"] is JsonArray array)
            foreach (var item in array)
                args.Add(DecodeArg(item));
        return new Msg(name, [.. args]);
    }

    private static object? DecodeArg(JsonNode? node) => node switch
    {
        null => null,
        JsonObject value when value.ContainsKey("k") => FromNode(value),
        JsonObject value when value["t"] is JsonValue t && t.TryGetValue<string>(out var iso) &&
            DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) => at,
        JsonValue value when value.GetValueKind() == JsonValueKind.Number && value.TryGetValue<long>(out var number) => number,
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        _ => node.ToJsonString()
    };
}
