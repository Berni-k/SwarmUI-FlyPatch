using System.IO;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Text2Image;
using SwarmUI.Utils;

namespace FlyPatch;

/// <summary>
/// The '&lt;flypatch:name&gt;' prompt tag: runs a saved FlyPatch script for this generation, with optional settings ('&lt;flypatch[amount=0.8]:name&gt;').
/// The texts of the scripts the tags ran are kept in <see cref="FlyPatchExtension.PromptScriptsParam"/>, which goes into the image's parameters,
/// so reusing them runs the same scripts on any server: tags use those texts before the saved scripts.
/// </summary>
public static class FlyPatchPromptTags
{
    /// <summary>One script a prompt tag runs.</summary>
    public class TagRun
    {
        /// <summary>The script name, as written in the tag.</summary>
        public string Name;

        /// <summary>The script text that runs.</summary>
        public string Text;

        /// <summary>The tag's settings for the script's 'param's, or null.</summary>
        public Dictionary<string, string> Settings;
    }

    /// <summary>Registers the prompt tag.</summary>
    public static void Register()
    {
        T2IPromptHandling.PromptTagProcessors["flypatch"] = ProcessTag;
        T2IPromptHandling.PromptTagLengthEstimators["flypatch"] = (data, context) => "";
    }

    /// <summary>Handles one '&lt;flypatch[settings]:name&gt;' tag: queues the script for this generation and removes the tag from the prompt.</summary>
    public static string ProcessTag(string data, T2IPromptHandling.PromptTagContext context)
    {
        string rawSettings = context.PreData is null ? null : context.Parse(context.PreData);
        string written = context.Parse(data).Trim();
        string name = FlyPatchAPI.CleanName(written);
        if (name is null)
        {
            context.TrackWarning("The 'flypatch' prompt tag needs the name of a saved FlyPatch script, eg '<flypatch:upscale>'.");
            return "";
        }
        T2IParamInput input = context.Input;
        Session session = input.SourceSession;
        if (session is null || !session.User.HasPermission(FlyPatchAPI.ScriptPermission))
        {
            context.TrackWarning($"FlyPatch script '{name}' was ignored: you don't have permission to use FlyPatch scripts.");
            return "";
        }
        JObject state = ReadState(input);
        string text = state["carried"]?[name]?.Type == JTokenType.String ? $"{state["carried"][name]}" : null;
        if (text is null)
        {
            string path = FlyPatchAPI.FindScript(session, name);
            text = path is null ? null : File.ReadAllText(path);
        }
        if (text is null)
        {
            context.TrackWarning($"FlyPatch script '{name}' was ignored: it isn't saved on this server, and the parameters don't carry a copy of it.");
            return "";
        }
        Dictionary<string, string> settings = ParseSettings(rawSettings, out List<string> badSettings);
        foreach (string bad in badSettings)
        {
            context.TrackWarning($"FlyPatch script '{name}': the setting '{bad}' was ignored (write settings as 'name=value', separated by commas).");
        }
        JArray runs = state["runs"] as JArray;
        JObject run = new() { ["name"] = name, ["text"] = text };
        if (settings is not null)
        {
            run["settings"] = JObject.FromObject(settings);
        }
        runs.Add(run);
        input.Set(FlyPatchExtension.PromptRunsParam, state.ToString(Newtonsoft.Json.Formatting.None));
        JObject used = [];
        foreach (JToken usedRun in runs)
        {
            used[$"{usedRun["name"]}"] = usedRun["text"];
        }
        input.Set(FlyPatchExtension.PromptScriptsParam, used.ToString(Newtonsoft.Json.Formatting.None));
        return "";
    }

    /// <summary>
    /// This generation's tag state: {"carried": {name: text}, "runs": [{name, text, settings?}]}. The carried texts are the ones the request brought
    /// (eg from a reused image), read on the first tag, before the tags replace the parameter with the scripts they actually ran.
    /// </summary>
    public static JObject ReadState(T2IParamInput input)
    {
        if (input.TryGet(FlyPatchExtension.PromptRunsParam, out string stateText) && ParseObject(stateText) is JObject state && state["runs"] is JArray && state["carried"] is JObject)
        {
            return state;
        }
        JObject carried = input.TryGet(FlyPatchExtension.PromptScriptsParam, out string carriedText) ? ParseObject(carriedText) : null;
        return new JObject() { ["carried"] = carried ?? [], ["runs"] = new JArray() };
    }

    /// <summary>Parses a JSON object, or returns null if the text isn't one.</summary>
    public static JObject ParseObject(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        try
        {
            return JToken.Parse(text) as JObject;
        }
        catch (Newtonsoft.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>Parses a tag's settings, eg "amount=0.8, method=lanczos". Returns null for none; entries without a name and '=' go to <paramref name="bad"/>.</summary>
    public static Dictionary<string, string> ParseSettings(string text, out List<string> bad)
    {
        bad = [];
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        Dictionary<string, string> settings = [];
        foreach (string part in text.Split(','))
        {
            string entry = part.Trim();
            if (entry.Length == 0)
            {
                continue;
            }
            int equals = entry.IndexOf('=');
            string key = equals > 0 ? entry[..equals].Trim() : "";
            if (key.Length == 0)
            {
                bad.Add(entry);
                continue;
            }
            settings[key] = entry[(equals + 1)..].Trim();
        }
        return settings.Count > 0 ? settings : null;
    }

    /// <summary>The scripts this generation's prompt tags run, in prompt order.</summary>
    public static List<TagRun> RunsFor(T2IParamInput input)
    {
        List<TagRun> result = [];
        if (input is null || !input.TryGet(FlyPatchExtension.PromptRunsParam, out string stateText) || ParseObject(stateText)?["runs"] is not JArray runs)
        {
            return result;
        }
        foreach (JToken run in runs)
        {
            if (run is not JObject obj || obj["name"] is null || obj["text"]?.Type != JTokenType.String)
            {
                continue;
            }
            result.Add(new TagRun()
            {
                Name = $"{obj["name"]}",
                Text = $"{obj["text"]}",
                Settings = obj["settings"] is JObject settings ? settings.Properties().ToDictionary(p => p.Name, p => $"{p.Value}") : null
            });
        }
        return result;
    }
}
