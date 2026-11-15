using FlyPatch.Lang;
using FlyPatch.Runtime;
using Newtonsoft.Json.Linq;

namespace FlyPatch.Diff;

/// <summary>Reads a ComfyUI workflow file, in API format or in the frontend's saved (UI) format, which is converted to API format.</summary>
public static class WorkflowFormat
{
    /// <summary>Values ComfyUI's frontend stores after a seed-like widget for its "control after generate" setting.</summary>
    public static readonly HashSet<string> ControlValues = ["fixed", "increment", "decrement", "randomize"];

    /// <summary>Frontend-only node types that never reach the backend (comments, and helpers resolved while converting).</summary>
    public static readonly HashSet<string> FrontendOnly = ["Note", "MarkdownNote", "Reroute", "PrimitiveNode"];

    /// <summary>Node mode for muted nodes (left out of the workflow, along with links from them).</summary>
    public const int ModeMuted = 2;

    /// <summary>Node mode for bypassed nodes (left out, with their users wired to a matching input).</summary>
    public const int ModeBypassed = 4;

    /// <summary>
    /// Returns the workflow in API format. <paramref name="format"/> is set to "api" or "ui".
    /// Anything that couldn't be converted exactly is described in <paramref name="notes"/>. Throws a <see cref="FlyPatchException"/> if it isn't a workflow at all.
    /// </summary>
    public static JObject ToApi(JToken file, ObjectInfo info, List<string> notes, out string format)
    {
        if (file is not JObject obj)
        {
            throw new FlyPatchException("the file isn't a ComfyUI workflow (expected a JSON object)");
        }
        if (obj["nodes"] is JArray)
        {
            format = "ui";
            return FromUi(obj, info, notes);
        }
        if (obj["prompt"] is JObject wrapped && IsApi(wrapped))
        {
            obj = wrapped;
        }
        if (IsApi(obj))
        {
            format = "api";
            return obj;
        }
        throw new FlyPatchException("the file isn't a ComfyUI workflow (expected a saved workflow or an API-format export)");
    }

    /// <summary>True if the object looks like an API-format workflow: every entry is a node with a class_type.</summary>
    public static bool IsApi(JObject obj)
    {
        return obj.Count > 0 && obj.Properties().All(p => p.Value is JObject node && node["class_type"] is not null);
    }

    /// <summary>A link in the UI format: source node and output slot.</summary>
    public record struct UiLink(string From, int Slot);

    /// <summary>Converts the frontend's saved format ('nodes' and 'links' arrays, widget values by position) to API format, using the node definitions to name widget values.</summary>
    public static JObject FromUi(JObject file, ObjectInfo info, List<string> notes)
    {
        if (file["definitions"]?["subgraphs"] is JArray subgraphs && subgraphs.Count > 0)
        {
            notes.Add("the workflow contains subgraphs, which aren't supported; their nodes are left out");
        }
        Dictionary<string, JObject> nodes = [];
        foreach (JToken token in (JArray)file["nodes"])
        {
            if (token is JObject node && node["id"] is not null)
            {
                nodes[$"{node["id"]}"] = node;
            }
        }
        Dictionary<string, UiLink> links = [];
        if (file["links"] is JArray linkArray)
        {
            foreach (JToken link in linkArray)
            {
                if (link is JArray arr && arr.Count >= 5)
                {
                    links[$"{arr[0]}"] = new UiLink($"{arr[1]}", arr[2].Value<int>());
                }
                else if (link is JObject linkObj && linkObj["id"] is not null)
                {
                    links[$"{linkObj["id"]}"] = new UiLink($"{linkObj["origin_id"]}", linkObj["origin_slot"].Value<int>());
                }
            }
        }
        int modeOf(JObject node) => node["mode"]?.Type == JTokenType.Integer ? node["mode"].Value<int>() : 0;
        // What an input link really points at, looking through reroutes and bypassed nodes: an API link, a constant (from a primitive node), or null.
        JToken resolve(JToken linkId, int depth)
        {
            if (linkId is null || linkId.Type == JTokenType.Null || depth > 64 || !links.TryGetValue($"{linkId}", out UiLink link) || !nodes.TryGetValue(link.From, out JObject source))
            {
                return null;
            }
            string type = $"{source["type"]}";
            if (type == "Reroute")
            {
                return resolve((source["inputs"] as JArray)?.FirstOrDefault()?["link"], depth + 1);
            }
            if (type == "PrimitiveNode")
            {
                return (source["widgets_values"] as JArray)?.FirstOrDefault()?.DeepClone();
            }
            int mode = modeOf(source);
            if (mode == ModeMuted)
            {
                return null;
            }
            if (mode == ModeBypassed)
            {
                string outType = $"{(source["outputs"] as JArray)?.ElementAtOrDefault(link.Slot)?["type"]}";
                JToken through = (source["inputs"] as JArray)?.FirstOrDefault(i => $"{i["type"]}" == outType && i["link"] is not null && i["link"].Type != JTokenType.Null);
                return through is null ? null : resolve(through["link"], depth + 1);
            }
            return new JArray(link.From, link.Slot);
        }
        JObject result = [];
        int skipped = 0;
        HashSet<string> unknown = [];
        foreach ((string id, JObject node) in nodes)
        {
            string type = $"{node["type"]}";
            if (FrontendOnly.Contains(type))
            {
                continue;
            }
            if (modeOf(node) == ModeMuted || modeOf(node) == ModeBypassed)
            {
                skipped++;
                continue;
            }
            NodeDef def = info.Get(type);
            JObject inputs = [];
            Dictionary<string, JToken> linked = [];
            foreach (JToken input in node["inputs"] as JArray ?? [])
            {
                JToken target = resolve(input["link"], 0);
                if (target is not null)
                {
                    linked[$"{input["name"]}"] = target;
                }
            }
            if (def is null)
            {
                unknown.Add(type);
                foreach ((string name, JToken value) in linked)
                {
                    inputs[name] = value;
                }
                result[id] = new JObject() { ["class_type"] = type, ["inputs"] = inputs };
                continue;
            }
            JToken widgetValues = node["widgets_values"];
            // Fields of repeated rows are left out: how the frontend saves them isn't known here.
            List<InputDef> widgets = [.. def.InputList.Where(i => i.IsWidget && !i.GroupRow)];
            if (widgetValues is JObject byName)
            {
                foreach (InputDef widget in widgets)
                {
                    if (widget.AppliesTo(inputs) && byName.TryGetValue(widget.Name, out JToken value))
                    {
                        inputs[widget.Name] = value.DeepClone();
                    }
                }
            }
            else if (widgetValues is JArray values)
            {
                // Values beyond one per widget (eg "control after generate"). A dynamic dropdown's sub-widgets are only there for its chosen option,
                // so they're counted once that's known.
                int extra = values.Count - widgets.Count(w => w.ParentInput is null);
                int index = 0;
                foreach (InputDef widget in widgets)
                {
                    if (index >= values.Count)
                    {
                        break;
                    }
                    if (!widget.AppliesTo(inputs))
                    {
                        continue;
                    }
                    if (widget.ParentInput is not null)
                    {
                        extra--;
                    }
                    inputs[widget.Name] = values[index++].DeepClone();
                    bool nextIsControl = index < values.Count && values[index].Type == JTokenType.String && ControlValues.Contains($"{values[index]}");
                    if (extra > 0 && index < values.Count && (widget.ControlAfterGenerate || ((widget.Type == "INT" || widget.Type == "FLOAT") && nextIsControl)))
                    {
                        index++;
                        extra--;
                    }
                    if (extra > 0 && index < values.Count && widget.HasUpload)
                    {
                        index++;
                        extra--;
                    }
                }
            }
            foreach ((string name, JToken value) in linked)
            {
                inputs[name] = value;
            }
            // Keep the definition's input order, for readable output.
            JObject ordered = [];
            foreach (InputDef inputDef in def.InputList)
            {
                if (inputs.TryGetValue(inputDef.Name, out JToken value))
                {
                    ordered[inputDef.Name] = value;
                }
            }
            foreach (JProperty prop in inputs.Properties())
            {
                if (!ordered.ContainsKey(prop.Name))
                {
                    ordered[prop.Name] = prop.Value;
                }
            }
            result[id] = new JObject() { ["class_type"] = type, ["inputs"] = ordered };
        }
        // Links into nodes that were left out (muted, unknown frontend types) are dropped, as Comfy would.
        foreach (JProperty prop in result.Properties())
        {
            JObject inputs = (JObject)prop.Value["inputs"];
            foreach (JProperty input in inputs.Properties().ToList())
            {
                if (input.Value is JArray arr && arr.Count == 2 && arr[1].Type == JTokenType.Integer && !result.ContainsKey($"{arr[0]}") && nodes.ContainsKey($"{arr[0]}"))
                {
                    input.Remove();
                }
            }
        }
        if (skipped > 0)
        {
            notes.Add($"{skipped} muted or bypassed node{(skipped == 1 ? "" : "s")} left out, as ComfyUI would");
        }
        if (unknown.Count > 0)
        {
            notes.Add($"unknown node types (missing custom nodes, or group nodes): {string.Join(", ", unknown.Order())}; their widget values couldn't be read");
        }
        return result;
    }
}
