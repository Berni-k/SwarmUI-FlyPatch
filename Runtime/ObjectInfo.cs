using FreneticUtilities.FreneticExtensions;
using Newtonsoft.Json.Linq;
using SwarmUI.Builtin_ComfyUIBackend;

namespace FlyPatch.Runtime;

/// <summary>Definition of one node input, from Comfy's object_info.</summary>
public class InputDef
{
    /// <summary>Widget (non-link) input types.</summary>
    public static readonly HashSet<string> WidgetTypes = ["INT", "FLOAT", "STRING", "BOOLEAN", "COMBO"];

    /// <summary>
    /// ComfyUI's newer widget types, whose values are typed in (a color string, a bounding box object, a curve, ...). They can usually also be connected.
    /// Widgets of other types are recognized by their 'socketless' or 'widgetType' flag, or a default value (see <see cref="AcceptsValue"/>).
    /// </summary>
    public static readonly HashSet<string> ValueTypes = ["COLOR", "COLORS", "BOUNDING_BOX", "BOUNDING_BOXES", "CURVE", "RANGE", "VIDEO_EDIT", "WEBCAM", "IMAGECOMPARE",
        "RESOLUTION_PREVIEW", "COMPOSITOR", "CAMERA_INFO_STATE"];

    /// <summary>True if the input takes a typed-in value (beyond the basic widget types): set when reading the node's description.</summary>
    public bool AcceptsValue;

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

    /// <summary>True if this input only takes a link (rather than a widget value).</summary>
    public bool IsLinkType => !AcceptsValue && !WidgetTypes.Contains(Type);

    /// <summary>True if the node declares the input with 'forceInput', so ComfyUI's frontend shows a socket instead of a widget.</summary>
    public bool ForceInput;

    /// <summary>True if ComfyUI's frontend adds a "control after generate" widget after this one (its value follows this one in saved workflows).</summary>
    public bool ControlAfterGenerate;

    /// <summary>True if ComfyUI's frontend adds an upload button widget after this one (eg LoadImage's 'image'), which also stores a value in saved workflows.</summary>
    public bool HasUpload;

    /// <summary>True if ComfyUI's frontend shows this input as a widget, so saved (UI-format) workflows store its value in 'widgets_values'.</summary>
    public bool IsWidget => !IsLinkType && !ForceInput;

    /// <summary>
    /// For a sub-input of a dynamic dropdown (ComfyUI's DynamicCombo, eg 'mode.scale' under 'mode'): the dropdown (which can itself be a sub-input of
    /// another), and its choice that brings this input in. Both null for ordinary inputs.
    /// </summary>
    public InputDef Parent;

    /// <summary>The choice of <see cref="Parent"/> that brings this input in, or null.</summary>
    public string ParentChoice;

    /// <summary>The name of <see cref="Parent"/>, or null.</summary>
    public string ParentInput => Parent?.Name;

    /// <summary>How many dropdowns this input is under (0 for ordinary inputs).</summary>
    public int Depth => Parent is null ? 0 : Parent.Depth + 1;

    /// <summary>True for a field of a row of a group of repeated rows (eg 'loras.0.lora_name'). Saved (UI-format) workflows aren't read for these.</summary>
    public bool GroupRow;

    /// <summary>True if the input applies to a node with these inputs: always, except that a dynamic dropdown's sub-input only applies while the dropdown does and has its choice.</summary>
    public bool AppliesTo(JObject inputs)
    {
        return Parent is null || (Parent.AppliesTo(inputs) && $"{inputs[Parent.Name]}" == ParentChoice);
    }

    /// <summary>
    /// This definition and another of the same name (the same sub-input under another choice of its dropdown) as one, for when the choice isn't known:
    /// takes whatever either takes.
    /// </summary>
    public InputDef MergedWith(InputDef other)
    {
        InputDef merged = (InputDef)MemberwiseClone();
        merged.Parent = null;
        merged.ParentChoice = null;
        merged.Type = Type == other.Type ? Type : "*";
        merged.AcceptsValue = !IsLinkType || !other.IsLinkType;
        merged.Options = Options is null || other.Options is null ? null : [.. Options.Union(other.Options)];
        return merged;
    }
}

/// <summary>Definition of one node class, from Comfy's object_info.</summary>
public class NodeDef
{
    /// <summary>The class_type.</summary>
    public string ClassName;

    /// <summary>Inputs by name, required ones first, in declaration order.</summary>
    public List<InputDef> InputList = [];

    /// <summary>Inputs by name. A sub-input that several choices of a dynamic dropdown have (eg SaveVideo's 'format.codec') is merged into one here; see <see cref="Find"/>.</summary>
    public Dictionary<string, InputDef> Inputs = [];

    /// <summary>
    /// The definition of an input on a node with these inputs, or null if there's none. Where several choices of a dynamic dropdown have a sub-input of
    /// the name, it's the one under the chosen ones (or all of them merged, if none of them is chosen).
    /// </summary>
    public InputDef Find(string name, JObject inputs)
    {
        if (!Inputs.TryGetValue(name, out InputDef byName))
        {
            return null;
        }
        return InputList.Where(i => i.Name == name).FirstOrDefault(i => i.Parent is not null && i.AppliesTo(inputs)) ?? byName;
    }

    /// <summary>How many dynamic dropdowns the named input is under (0 for ordinary and unknown inputs).</summary>
    public int DepthOf(string name)
    {
        return InputList.FirstOrDefault(i => i.Name == name)?.Depth ?? 0;
    }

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
                // A "match type" output has whatever type came into its input: any type, as far as FlyPatch can tell.
                def.OutputTypes.Add(output is JArray ? "COMBO" : ($"{output}" == MatchType ? "*" : $"{output}"));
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

    // Input types of ComfyUI's newer node API that stand for more than one plain input. In API-format workflows their parts are named with dots.

    /// <summary>A dynamic dropdown: its value is the chosen key, and each choice can bring its own extra inputs, named "dropdown.input".</summary>
    public const string DynamicComboType = "COMFY_DYNAMICCOMBO_V3";

    /// <summary>A growing list of one kind of input, named "list.prefix0", "list.prefix1", ... (or "list.name" from a list of names).</summary>
    public const string AutogrowType = "COMFY_AUTOGROW_V3";

    /// <summary>Repeated rows of a few widgets, named "group.0.field", "group.1.field", ...</summary>
    public const string DynamicGroupType = "COMFY_DYNAMICGROUP_V3";

    /// <summary>An input that takes any of its template's allowed types (and an output with the type that came in).</summary>
    public const string MatchType = "COMFY_MATCHTYPE_V3";

    /// <summary>
    /// Adds one section (required/optional) of inputs, with names after "<paramref name="namePrefix"/>." if given.
    /// A dynamic dropdown's choices add their inputs after it, tied to their choice (<paramref name="parent"/>, <paramref name="parentChoice"/>);
    /// a growing list and a group of rows are replaced by their numbered parts.
    /// </summary>
    public static void AddInputs(NodeDef def, JObject section, bool required, string namePrefix = null, InputDef parent = null, string parentChoice = null)
    {
        if (section is null)
        {
            return;
        }
        foreach (JProperty prop in section.Properties())
        {
            string name = namePrefix is null ? prop.Name : $"{namePrefix}.{prop.Name}";
            InputDef input = new() { Name = name, Required = required, Type = "*", Parent = parent, ParentChoice = parentChoice };
            JArray spec = prop.Value as JArray;
            JToken first = spec is not null && spec.Count > 0 ? spec[0] : prop.Value;
            JObject opts = spec is not null && spec.Count > 1 ? spec[1] as JObject : null;
            List<JObject> dynamicChoices = null;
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
                else if (input.Type == DynamicComboType && opts?["options"] is JArray dynamicOptions)
                {
                    // In a workflow the dropdown's value is just the chosen key, so it behaves like any other dropdown.
                    dynamicChoices = [.. dynamicOptions.OfType<JObject>().Where(o => o["key"] is not null)];
                    input.Type = "COMBO";
                    input.Options = [.. dynamicChoices.Select(o => $"{o["key"]}")];
                }
                else if (input.Type == AutogrowType && opts?["template"] is JObject growTemplate)
                {
                    AddAutogrowInputs(def, name, growTemplate, required, parent, parentChoice);
                    continue;
                }
                else if (input.Type == DynamicGroupType && opts?["template"] is JObject groupTemplate)
                {
                    int rows = Math.Clamp(opts["max"]?.Type == JTokenType.Integer ? opts["max"].Value<int>() : 20, 0, 20);
                    int minRows = opts["min"]?.Type == JTokenType.Integer ? opts["min"].Value<int>() : 0;
                    int firstRowInput = def.InputList.Count;
                    for (int row = 0; row < rows; row++)
                    {
                        AddInputs(def, groupTemplate["required"] as JObject, required && row < minRows, $"{name}.{row}", parent, parentChoice);
                        AddInputs(def, groupTemplate["optional"] as JObject, false, $"{name}.{row}", parent, parentChoice);
                    }
                    foreach (InputDef rowInput in def.InputList.Skip(firstRowInput))
                    {
                        rowInput.GroupRow = true;
                    }
                    continue;
                }
                else if (input.Type == MatchType)
                {
                    string allowed = $"{opts?["template"]?["allowed_types"]}";
                    input.Type = string.IsNullOrWhiteSpace(allowed) ? "*" : allowed;
                }
            }
            input.Default = opts?["default"];
            if (input.Default?.Type == JTokenType.Null)
            {
                input.Default = null;
            }
            input.DefaultDeclared = input.Default is not null;
            // Takes a typed-in value: a widget type (also as part of a union like "FLOAT,INT"), a widget flag, or a default value to start from.
            input.AcceptsValue = input.Type.SplitFast(',').Any(t => InputDef.WidgetTypes.Contains(t) || InputDef.ValueTypes.Contains(t))
                || opts?["socketless"]?.Type == JTokenType.Boolean && opts["socketless"].Value<bool>()
                || opts?["widgetType"] is not null || input.DefaultDeclared;
            input.ForceInput = opts?["forceInput"]?.Type == JTokenType.Boolean && opts["forceInput"].Value<bool>();
            input.ControlAfterGenerate = opts?["control_after_generate"]?.Type == JTokenType.Boolean && opts["control_after_generate"].Value<bool>();
            input.HasUpload = opts is not null && opts.Properties().Any(p => p.Name.EndsWith("_upload") && p.Value.Type == JTokenType.Boolean && p.Value.Value<bool>());
            if (input.Default is null && input.Options is not null && input.Options.Count > 0)
            {
                input.Default = input.Options[0];
            }
            def.InputList.Add(input);
            def.Inputs[input.Name] = def.Inputs.TryGetValue(input.Name, out InputDef same) ? same.MergedWith(input) : input;
            foreach (JObject choice in dynamicChoices ?? [])
            {
                // Required once chosen, also when the dropdown itself is optional, as in ComfyUI.
                AddInputs(def, choice["inputs"]?["required"] as JObject, true, name, input, $"{choice["key"]}");
                AddInputs(def, choice["inputs"]?["optional"] as JObject, false, name, input, $"{choice["key"]}");
            }
        }
    }

    /// <summary>Adds a growing list's numbered inputs ("list.prefix0", ...), each like its template input. The first 'min' are required (if the template input is).</summary>
    public static void AddAutogrowInputs(NodeDef def, string name, JObject template, bool required, InputDef parent, string parentChoice)
    {
        JObject inputs = template["input"] as JObject;
        JObject requiredSection = inputs?["required"] as JObject;
        bool templateRequired = requiredSection is not null && requiredSection.Count > 0;
        JProperty itemSpec = (templateRequired ? requiredSection : inputs?["optional"] as JObject)?.Properties().FirstOrDefault();
        if (itemSpec is null)
        {
            return;
        }
        List<string> names;
        if (template["names"] is JArray fixedNames)
        {
            names = [.. fixedNames.Select(n => $"{n}")];
        }
        else
        {
            int max = Math.Clamp(template["max"]?.Type == JTokenType.Integer ? template["max"].Value<int>() : 10, 0, 100);
            names = [.. Enumerable.Range(0, max).Select(i => $"{template["prefix"]}{i}")];
        }
        int min = template["min"]?.Type == JTokenType.Integer ? template["min"].Value<int>() : 1;
        for (int i = 0; i < names.Count; i++)
        {
            AddInputs(def, new JObject() { [names[i]] = itemSpec.Value.DeepClone() }, required && templateRequired && i < min, name, parent, parentChoice);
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
