using FreneticUtilities.FreneticExtensions;
using Newtonsoft.Json.Linq;
using SwarmUI.Builtin_ComfyUIBackend;

namespace FlyPatch.Runtime;

/// <summary>Definition of one node input, from Comfy's object_info.</summary>
public class InputDef
{
    /// <summary>Widget (non-link) input types.</summary>
    public static readonly HashSet<string> WidgetTypes = ["INT", "FLOAT", "STRING", "BOOLEAN", "COMBO"];

    /// <summary>Input name.</summary>
    public string Name;

    /// <summary>Comfy type ("MODEL", "INT", "COMBO", ...).</summary>
    public string Type;

    /// <summary>True if required (false for optional inputs).</summary>
    public bool Required;

    /// <summary>For COMBO inputs: the allowed values.</summary>
    public List<string> Options;

    /// <summary>The default value, if any (for dropdowns without a declared default, the first option).</summary>
    public JToken Default;

    /// <summary>True if the node declares the default itself (false when <see cref="Default"/> is only a dropdown's first option, which depends on what's installed).</summary>
    public bool DefaultDeclared;

    /// <summary>True if this input takes a link (rather than a widget value).</summary>
    public bool IsLinkType => !WidgetTypes.Contains(Type);

    /// <summary>True if the node declares the input with 'forceInput', so ComfyUI's frontend shows a socket instead of a widget.</summary>
    public bool ForceInput;

    /// <summary>True if ComfyUI's frontend adds a "control after generate" widget after this one (its value follows this one in saved workflows).</summary>
    public bool ControlAfterGenerate;

    /// <summary>True if ComfyUI's frontend adds an upload button widget after this one (eg LoadImage's 'image'), which also stores a value in saved workflows.</summary>
    public bool HasUpload;

    /// <summary>True if ComfyUI's frontend shows this input as a widget, so saved (UI-format) workflows store its value in 'widgets_values'.</summary>
    public bool IsWidget => !IsLinkType && !ForceInput;
}

/// <summary>Definition of one node class, from Comfy's object_info.</summary>
public class NodeDef
{
    /// <summary>The class_type.</summary>
    public string ClassName;

    /// <summary>Inputs by name, required ones first, in declaration order.</summary>
    public List<InputDef> InputList = [];

    /// <summary>Inputs by name.</summary>
    public Dictionary<string, InputDef> Inputs = [];

    /// <summary>Output types, by index.</summary>
    public List<string> OutputTypes = [];

    /// <summary>Output names, by index.</summary>
    public List<string> OutputNames = [];

    /// <summary>Parses a node definition from its object_info entry.</summary>
    public static NodeDef Parse(string className, JObject raw)
    {
        NodeDef def = new() { ClassName = className };
        if (raw["input"] is JObject inputs)
        {
            AddInputs(def, inputs["required"] as JObject, true);
            AddInputs(def, inputs["optional"] as JObject, false);
        }
        if (raw["output"] is JArray outputs)
        {
            foreach (JToken output in outputs)
            {
                def.OutputTypes.Add(output is JArray ? "COMBO" : $"{output}");
            }
        }
        if (raw["output_name"] is JArray names)
        {
            foreach (JToken name in names)
            {
                def.OutputNames.Add($"{name}");
            }
        }
        while (def.OutputNames.Count < def.OutputTypes.Count)
        {
            def.OutputNames.Add(def.OutputTypes[def.OutputNames.Count]);
        }
        return def;
    }

    /// <summary>Adds one section (required/optional) of inputs.</summary>
    public static void AddInputs(NodeDef def, JObject section, bool required)
    {
        if (section is null)
        {
            return;
        }
        foreach (JProperty prop in section.Properties())
        {
            InputDef input = new() { Name = prop.Name, Required = required, Type = "*" };
            JArray spec = prop.Value as JArray;
            JToken first = spec is not null && spec.Count > 0 ? spec[0] : prop.Value;
            JObject opts = spec is not null && spec.Count > 1 ? spec[1] as JObject : null;
            if (first is JArray optionList)
            {
                input.Type = "COMBO";
                input.Options = [.. optionList.Select(o => $"{o}")];
            }
            else if (first is not null && first.Type == JTokenType.String)
            {
                input.Type = $"{first}";
                if (input.Type == "COMBO" && opts?["options"] is JArray v3Options)
                {
                    input.Options = [.. v3Options.Select(o => $"{o}")];
                }
            }
            input.Default = opts?["default"];
            input.DefaultDeclared = input.Default is not null;
            input.ForceInput = opts?["forceInput"]?.Type == JTokenType.Boolean && opts["forceInput"].Value<bool>();
            input.ControlAfterGenerate = opts?["control_after_generate"]?.Type == JTokenType.Boolean && opts["control_after_generate"].Value<bool>();
            input.HasUpload = opts is not null && opts.Properties().Any(p => p.Name.EndsWith("_upload") && p.Value.Type == JTokenType.Boolean && p.Value.Value<bool>());
            if (input.Default is null && input.Options is not null && input.Options.Count > 0)
            {
                input.Default = input.Options[0];
            }
            def.InputList.Add(input);
            def.Inputs[input.Name] = input;
        }
    }
}

/// <summary>Merged view of Comfy's object_info across all running Comfy backends.</summary>
public class ObjectInfo
{
    /// <summary>Raw merged class entries.</summary>
    public Dictionary<string, JObject> Raw = [];

    /// <summary>Parsed definitions, filled lazily.</summary>
    public ConcurrentDictionary<string, NodeDef> Defs = new();

    /// <summary>True if any backend data was available.</summary>
    public bool Available => Raw.Count > 0;

    /// <summary>The source objects the current cache was built from.</summary>
    public static List<JObject> CachedSources = [];

    /// <summary>The current cached instance.</summary>
    public static ObjectInfo Cached = new();

    /// <summary>Lock for rebuilding the cache.</summary>
    public static readonly object CacheLock = new();

    /// <summary>Gets the current merged object info, rebuilding it if any backend's data has changed.</summary>
    public static ObjectInfo Current()
    {
        List<JObject> sources = [];
        try
        {
            foreach (ComfyUIAPIAbstractBackend backend in ComfyUIBackendExtension.RunningComfyBackends)
            {
                if (backend.RawObjectInfo is not null)
                {
                    sources.Add(backend.RawObjectInfo);
                }
            }
        }
        catch (Exception ex)
        {
            SwarmUI.Utils.Logs.Debug($"FlyPatch: couldn't read ComfyUI node info: {ex.Message}");
        }
        lock (CacheLock)
        {
            if (sources.Count == CachedSources.Count && sources.Zip(CachedSources).All(p => ReferenceEquals(p.First, p.Second)))
            {
                return Cached;
            }
            ObjectInfo info = new();
            foreach (JObject source in sources)
            {
                foreach (JProperty prop in source.Properties())
                {
                    if (prop.Value is JObject obj && !info.Raw.ContainsKey(prop.Name))
                    {
                        info.Raw[prop.Name] = obj;
                    }
                }
            }
            CachedSources = sources;
            Cached = info;
            return info;
        }
    }

    /// <summary>Returns true if the class is known.</summary>
    public bool HasClass(string className)
    {
        return Raw.ContainsKey(className);
    }

    /// <summary>Gets the definition of a class, or null if unknown.</summary>
    public NodeDef Get(string className)
    {
        if (className is null || !Raw.TryGetValue(className, out JObject raw))
        {
            return null;
        }
        return Defs.GetOrAdd(className, c => NodeDef.Parse(c, raw));
    }

    /// <summary>Returns the known class names closest to the given (unknown) one, for suggestions.</summary>
    public List<string> Suggest(string className, int count = 3)
    {
        return Fuzzy.Closest(className, Raw.Keys, count);
    }
}

/// <summary>Small fuzzy-matching helpers for "did you mean" suggestions.</summary>
public static class Fuzzy
{
    /// <summary>Case-insensitive Levenshtein distance.</summary>
    public static int Distance(string a, string b)
    {
        a = a.ToLowerFast();
        b = b.ToLowerFast();
        int[] prev = new int[b.Length + 1];
        int[] cur = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++)
        {
            prev[j] = j;
        }
        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }

    /// <summary>Returns the closest candidates to the query, nearest first, skipping anything wildly different.</summary>
    public static List<string> Closest(string query, IEnumerable<string> candidates, int count)
    {
        int limit = Math.Max(3, query.Length / 2);
        return [.. candidates.Select(c => (c, Distance(query, c))).Where(p => p.Item2 <= limit).OrderBy(p => p.Item2).ThenBy(p => p.c).Take(count).Select(p => p.c)];
    }

    /// <summary>Formats a suggestion suffix like " (did you mean 'x' or 'y'?)", or empty if none.</summary>
    public static string DidYouMean(List<string> suggestions)
    {
        if (suggestions.Count == 0)
        {
            return "";
        }
        return $" (did you mean {string.Join(" or ", suggestions.Select(s => $"'{s}'"))}?)";
    }
}
