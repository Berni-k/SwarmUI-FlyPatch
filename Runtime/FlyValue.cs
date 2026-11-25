using System.Globalization;
using FlyPatch.Lang;
using Newtonsoft.Json.Linq;

namespace FlyPatch.Runtime;

/// <summary>Kinds of runtime values.</summary>
public enum ValueKind
{
    Null, Bool, Int, Float, String, List, Object, Output, Node, NodeSet, Map
}

/// <summary>A FlyPatch runtime value.</summary>
public class FlyValue
{
    /// <summary>What kind of value this is.</summary>
    public ValueKind Kind;

    /// <summary>Value for <see cref="ValueKind.Bool"/>.</summary>
    public bool BoolValue;

    /// <summary>Value for <see cref="ValueKind.Int"/>.</summary>
    public long IntValue;

    /// <summary>Value for <see cref="ValueKind.Float"/>.</summary>
    public double FloatValue;

    /// <summary>Value for <see cref="ValueKind.String"/>.</summary>
    public string StringValue;

    /// <summary>Items for <see cref="ValueKind.List"/>.</summary>
    public List<FlyValue> ListValue;

    /// <summary>Entries for <see cref="ValueKind.Object"/> (a JSON object), in order. Keys are unique.</summary>
    public List<(string Key, FlyValue Value)> ObjectEntries;

    /// <summary>Node ID for <see cref="ValueKind.Output"/> and <see cref="ValueKind.Node"/>.</summary>
    public string NodeId;

    /// <summary>Output index for <see cref="ValueKind.Output"/>.</summary>
    public int OutputIndex;

    /// <summary>Matched node IDs for <see cref="ValueKind.NodeSet"/>, in node order.</summary>
    public List<string> NodeIds;

    /// <summary>For <see cref="ValueKind.NodeSet"/>: the selector was optional.</summary>
    public bool Optional;

    /// <summary>For <see cref="ValueKind.NodeSet"/>: description of the selector, for error messages.</summary>
    public string SelectorText;

    /// <summary>For <see cref="ValueKind.Map"/>: name, for error messages.</summary>
    public string MapName;

    /// <summary>For <see cref="ValueKind.Map"/>: key lookup. Returns null (not <see cref="Null"/>) for unknown keys.</summary>
    public Func<string, FlyValue> MapLookup;

    /// <summary>The null value.</summary>
    public static readonly FlyValue Null = new() { Kind = ValueKind.Null };

    /// <summary>The true value.</summary>
    public static readonly FlyValue True = new() { Kind = ValueKind.Bool, BoolValue = true };

    /// <summary>The false value.</summary>
    public static readonly FlyValue False = new() { Kind = ValueKind.Bool, BoolValue = false };

    /// <summary>Creates a bool value.</summary>
    public static FlyValue FromBool(bool b) => b ? True : False;

    /// <summary>Creates an int value.</summary>
    public static FlyValue FromInt(long i) => new() { Kind = ValueKind.Int, IntValue = i };

    /// <summary>Creates a float value.</summary>
    public static FlyValue FromFloat(double d) => new() { Kind = ValueKind.Float, FloatValue = d };

    /// <summary>Creates a string value (or null for a null string).</summary>
    public static FlyValue FromString(string s) => s is null ? Null : new() { Kind = ValueKind.String, StringValue = s };

    /// <summary>
    /// How deep lists and objects may nest. Everything that walks a value (display, JSON, comparing) goes as deep as it nests, so a pathological
    /// script could overflow the stack (which would end the whole server process). JSON deeper than 64 levels can't be read back anyway.
    /// </summary>
    public const int MaxDepth = 50;

    /// <summary>How deep lists and objects nest in this value: 0 for other kinds, 1 for a list of plain values.</summary>
    public int Depth = 0;

    /// <summary>The depth of a list or object holding the given values, failing past <see cref="MaxDepth"/>.</summary>
    public static int DepthAround(IEnumerable<FlyValue> values)
    {
        int depth = 1 + values.Select(v => v.Depth).DefaultIfEmpty(0).Max();
        if (depth > MaxDepth)
        {
            throw new FlyPatchException($"lists and objects can't be nested more than {MaxDepth} levels deep");
        }
        return depth;
    }

    /// <summary>What a value itself counts towards <see cref="Size"/>, about the memory it takes in a list, in characters.</summary>
    public const long BaseSize = 40;

    /// <summary>The size of a list's or object's contents (0 for other kinds). Values in it several times count each time, as they do when it's displayed or written.</summary>
    public long ContentSize = 0;

    /// <summary>Roughly how big the value is, in characters.</summary>
    public long Size => BaseSize + ContentSize + (StringValue is null ? 0 : StringValue.Length);

    /// <summary>Creates a list value.</summary>
    public static FlyValue FromList(List<FlyValue> items) => new() { Kind = ValueKind.List, ListValue = items, Depth = DepthAround(items), ContentSize = items.Sum(i => i.Size) };

    /// <summary>Creates an object value from its entries (keys unique, in order).</summary>
    public static FlyValue FromObject(List<(string Key, FlyValue Value)> entries) => new()
    {
        Kind = ValueKind.Object,
        ObjectEntries = entries,
        Depth = DepthAround(entries.Select(e => e.Value)),
        ContentSize = entries.Sum(e => e.Key.Length + e.Value.Size)
    };

    /// <summary>For an object: the value of a key, or null (not <see cref="Null"/>) if it has no such key.</summary>
    public FlyValue ObjectLookup(string key)
    {
        foreach ((string entryKey, FlyValue value) in ObjectEntries)
        {
            if (entryKey == key)
            {
                return value;
            }
        }
        return null;
    }

    /// <summary>Creates an output reference.</summary>
    public static FlyValue FromOutput(string nodeId, int index) => new() { Kind = ValueKind.Output, NodeId = nodeId, OutputIndex = index };

    /// <summary>Creates an output reference from a Comfy link array, or null if it isn't one.</summary>
    public static FlyValue FromPath(JArray path) => path is null ? Null : FromOutput($"{path[0]}", path[1].Value<int>());

    /// <summary>Creates a single-node reference.</summary>
    public static FlyValue FromNode(string nodeId) => new() { Kind = ValueKind.Node, NodeId = nodeId };

    /// <summary>Creates a selector result.</summary>
    public static FlyValue FromNodeSet(List<string> ids, bool optional, string text) => new() { Kind = ValueKind.NodeSet, NodeIds = ids, Optional = optional, SelectorText = text };

    /// <summary>Creates a lookup map (namespaces like '$model').</summary>
    public static FlyValue FromMap(string name, Func<string, FlyValue> lookup) => new() { Kind = ValueKind.Map, MapName = name, MapLookup = lookup };

    /// <summary>True for Int and Float.</summary>
    public bool IsNumber => Kind == ValueKind.Int || Kind == ValueKind.Float;

    /// <summary>True for values that refer to the graph (outputs, nodes, node sets).</summary>
    public bool IsGraphRef => Kind == ValueKind.Output || Kind == ValueKind.Node || Kind == ValueKind.NodeSet;

    /// <summary>Numeric value as a double.</summary>
    public double AsDouble => Kind == ValueKind.Int ? IntValue : FloatValue;

    /// <summary>Returns the Comfy link array for an output.</summary>
    public JArray ToPath() => [NodeId, OutputIndex];

    /// <summary>Readable type name, for error messages.</summary>
    public string TypeName => Kind switch
    {
        ValueKind.Null => "null",
        ValueKind.Bool => "boolean",
        ValueKind.Int => "integer",
        ValueKind.Float => "number",
        ValueKind.String => "string",
        ValueKind.List => "list",
        ValueKind.Object => "JSON object",
        ValueKind.Output => "node output",
        ValueKind.Node => "node",
        ValueKind.NodeSet => "selector result",
        ValueKind.Map => "namespace",
        _ => "value"
    };

    /// <summary>Truthiness, as used by 'if', 'and', 'or', 'not' and 'require'.</summary>
    public bool IsTruthy()
    {
        return Kind switch
        {
            ValueKind.Null => false,
            ValueKind.Bool => BoolValue,
            ValueKind.Int => IntValue != 0,
            ValueKind.Float => FloatValue != 0,
            ValueKind.String => StringValue.Length > 0,
            ValueKind.List => ListValue.Count > 0,
            ValueKind.Object => ObjectEntries.Count > 0,
            ValueKind.NodeSet => NodeIds.Count > 0,
            _ => true
        };
    }

    /// <summary>Converts to display text, for 'log', string concatenation and 'str()'.</summary>
    public string ToDisplay()
    {
        return Kind switch
        {
            ValueKind.Null => "null",
            ValueKind.Bool => BoolValue ? "true" : "false",
            ValueKind.Int => IntValue.ToString(CultureInfo.InvariantCulture),
            ValueKind.Float => FloatValue.ToString("R", CultureInfo.InvariantCulture),
            ValueKind.String => StringValue,
            ValueKind.List => "[" + string.Join(", ", ListValue.Select(v => v.Kind == ValueKind.String ? $"\"{v.StringValue}\"" : v.ToDisplay())) + "]",
            ValueKind.Object => ObjectEntries.Count == 0 ? "{}" : "{ " + string.Join(", ", ObjectEntries.Select(e => $"{e.Key}: {(e.Value.Kind == ValueKind.String ? $"\"{e.Value.StringValue}\"" : e.Value.ToDisplay())}")) + " }",
            ValueKind.Output => $"#{NodeId}.{OutputIndex}",
            ValueKind.Node => $"#{NodeId}",
            ValueKind.NodeSet => "{" + string.Join(", ", NodeIds.Select(i => $"#{i}")) + "}",
            ValueKind.Map => $"${MapName}",
            _ => "?"
        };
    }

    /// <summary>Converts to a Comfy JSON input value. Nodes become a link to their first output. Throws for values that can't be inputs.</summary>
    public JToken ToJson()
    {
        switch (Kind)
        {
            case ValueKind.Null:
                return null;
            case ValueKind.Bool:
                return new JValue(BoolValue);
            case ValueKind.Int:
                return new JValue(IntValue);
            case ValueKind.Float:
                return new JValue(FloatValue);
            case ValueKind.String:
                return new JValue(StringValue);
            case ValueKind.List:
                {
                    JArray arr = [];
                    foreach (FlyValue item in ListValue)
                    {
                        arr.Add(item.ToJson());
                    }
                    return arr;
                }
            case ValueKind.Object:
                {
                    JObject obj = [];
                    foreach ((string key, FlyValue value) in ObjectEntries)
                    {
                        obj[key] = value.ToJson() ?? JValue.CreateNull();
                    }
                    return obj;
                }
            case ValueKind.Output:
                return ToPath();
            case ValueKind.Node:
                return new JArray(NodeId, 0);
            case ValueKind.NodeSet:
                if (NodeIds.Count == 1)
                {
                    return new JArray(NodeIds[0], 0);
                }
                throw new FlyPatchException(NodeIds.Count == 0 ? $"'{SelectorText}' matched no nodes" : $"'{SelectorText}' matched {NodeIds.Count} nodes, but only one can be used here; add [first], [last] or a filter");
        }
        throw new FlyPatchException($"a {TypeName} can't be used as a node input value");
    }

    /// <summary>Converts a Comfy JSON input value into a FlyPatch value. Two-element [id, index] arrays pointing at existing nodes become output references.</summary>
    public static FlyValue FromJson(JToken token, JObject workflow)
    {
        if (token is null)
        {
            return Null;
        }
        switch (token.Type)
        {
            case JTokenType.Null:
            case JTokenType.Undefined:
                return Null;
            case JTokenType.Boolean:
                return FromBool(token.Value<bool>());
            case JTokenType.Integer:
                return FromInt(token.Value<long>());
            case JTokenType.Float:
                return FromFloat(token.Value<double>());
            case JTokenType.String:
                return FromString(token.Value<string>());
            case JTokenType.Array:
                {
                    JArray arr = (JArray)token;
                    if (IsLinkArray(arr, workflow))
                    {
                        return FromOutput($"{arr[0]}", arr[1].Value<int>());
                    }
                    return FromList([.. arr.Select(t => FromJson(t, workflow))]);
                }
            case JTokenType.Object:
                return FromObject([.. ((JObject)token).Properties().Select(p => (p.Name, FromJson(p.Value, workflow)))]);
        }
        return FromString(token.ToString());
    }

    /// <summary>Returns true if the given JSON array looks like a Comfy link to an existing node.</summary>
    public static bool IsLinkArray(JToken token, JObject workflow)
    {
        return token is JArray arr && arr.Count == 2 && (arr[0].Type == JTokenType.String || arr[0].Type == JTokenType.Integer) && arr[1].Type == JTokenType.Integer && (workflow is null || workflow.ContainsKey($"{arr[0]}"));
    }
}
