using System.IO;
using System.Text.RegularExpressions;
using FreneticUtilities.FreneticExtensions;
using FlyPatch.Runtime;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Builtin_ComfyUIBackend;
using SwarmUI.Core;
using SwarmUI.Media;
using SwarmUI.Text2Image;
using SwarmUI.Utils;
using SwarmUI.WebAPI;

namespace FlyPatch;

/// <summary>API routes for the FlyPatch editor: saved scripts, workflow previews and node info.</summary>
public static class FlyPatchAPI
{
    /// <summary>File extension for saved patch scripts.</summary>
    public const string FileExtension = ".flyp";

    /// <summary>Folder that holds saved patch scripts.</summary>
    public static string PatchDir => Utilities.CombinePathWithAbsolute(Program.DataDir, "FlyPatch");

    /// <summary>The permission needed to use the FlyPatch editor (the same one as for using patches).</summary>
    public static PermInfo Permission => ComfyUIBackendExtension.PermDynamicCustomWorkflows;

    /// <summary>Registers the API routes.</summary>
    public static void Register()
    {
        API.RegisterAPICall(FlyPatchListScripts, false, Permission);
        API.RegisterAPICall(FlyPatchLoadScript, false, Permission);
        API.RegisterAPICall(FlyPatchSaveScript, true, Permission);
        API.RegisterAPICall(FlyPatchDeleteScript, true, Permission);
        API.RegisterAPICall(FlyPatchPreview, false, Permission);
        API.RegisterAPICall(FlyPatchNodeInfo, false, Permission);
        API.RegisterAPICall(FlyPatchDiffWorkflow, false, Permission);
        API.RegisterAPICall(FlyPatchFullWorkflow, false, Permission);
    }

    [API.APIDescription("Generates the complete workflow for the given generation input, with or without the given FlyPatch script, eg to load it into the Comfy Workflow tab.", "\"workflow\": {...}")]
    public static async Task<JObject> FlyPatchFullWorkflow(Session session, JObject rawInput)
    {
        if (rawInput["input"] is not JObject genInput)
        {
            return new JObject() { ["error"] = "Missing 'input'." };
        }
        Dictionary<string, string> pathFingerprints = ResolveCachedValues(session, genInput, rawInput["new_fingerprints"] as JObject);
        if (pathFingerprints is null)
        {
            return new JObject() { ["need_full"] = true };
        }
        ComfyUIAPIAbstractBackend backend = ComfyUIBackendExtension.RunningComfyBackends.FirstOrDefault();
        if (backend is null)
        {
            return new JObject() { ["error"] = "Generating the workflow needs a running local ComfyUI backend." };
        }
        string script = rawInput["patched"]?.Value<bool>() == true ? $"{rawInput["script"]}" : "";
        string format = backend.SupportedFeatures.Contains("folderbackslash") ? "\\" : "/";
        (JObject workflow, string error, PatchRun _) = GenerateWith(session, genInput, script, format, [.. backend.SupportedFeatures], pathFingerprints);
        if (workflow is null)
        {
            return new JObject() { ["error"] = error };
        }
        return new JObject() { ["workflow"] = workflow };
    }

    /// <summary>Cleans a script name into a safe relative path (no extension), or returns null if nothing is left.</summary>
    public static string CleanName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }
        name = name.Trim();
        if (name.EndsWith(FileExtension, StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^FileExtension.Length];
        }
        name = Utilities.StrictFilenameClean(name);
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    /// <summary>Full file path for a cleaned script name.</summary>
    public static string PathFor(string cleanName)
    {
        return Path.Combine(PatchDir, cleanName + FileExtension);
    }

    [API.APIDescription("Lists the saved FlyPatch scripts.", "\"scripts\": [\"name\", \"folder/name\"]")]
    public static async Task<JObject> FlyPatchListScripts(Session session)
    {
        JArray scripts = [];
        if (Directory.Exists(PatchDir))
        {
            foreach (string file in Directory.EnumerateFiles(PatchDir, "*" + FileExtension, SearchOption.AllDirectories).Order())
            {
                string relative = Path.GetRelativePath(PatchDir, file).Replace('\\', '/');
                scripts.Add(relative[..^FileExtension.Length]);
            }
        }
        return new JObject() { ["scripts"] = scripts };
    }

    [API.APIDescription("Loads a saved FlyPatch script.", "\"name\": \"name\", \"script\": \"...\"")]
    public static async Task<JObject> FlyPatchLoadScript(Session session,
        [API.APIParameter("The script name, as given by FlyPatchListScripts.")] string name)
    {
        string clean = CleanName(name);
        if (clean is null || !File.Exists(PathFor(clean)))
        {
            return new JObject() { ["error"] = $"No saved FlyPatch script named '{name}'." };
        }
        return new JObject() { ["name"] = clean, ["script"] = await File.ReadAllTextAsync(PathFor(clean)) };
    }

    [API.APIDescription("Saves a FlyPatch script to disk.", "\"success\": true, \"name\": \"name\"")]
    public static async Task<JObject> FlyPatchSaveScript(Session session,
        [API.APIParameter("The script name. Use '/' for subfolders.")] string name,
        [API.APIParameter("The script text.")] string script,
        [API.APIParameter("If false, fail when a script with that name already exists.")] bool overwrite = true)
    {
        string clean = CleanName(name);
        if (clean is null)
        {
            return new JObject() { ["error"] = "Please give the script a name." };
        }
        string path = PathFor(clean);
        if (!overwrite && File.Exists(path))
        {
            return new JObject() { ["error"] = $"A script named '{clean}' already exists." };
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        await File.WriteAllTextAsync(path, script ?? "");
        Logs.Info($"User {session.User.UserID} saved FlyPatch script '{clean}'.");
        return new JObject() { ["success"] = true, ["name"] = clean };
    }

    [API.APIDescription("Deletes a saved FlyPatch script.", "\"success\": true")]
    public static async Task<JObject> FlyPatchDeleteScript(Session session,
        [API.APIParameter("The script name.")] string name)
    {
        string clean = CleanName(name);
        if (clean is null || !File.Exists(PathFor(clean)))
        {
            return new JObject() { ["error"] = $"No saved FlyPatch script named '{name}'." };
        }
        File.Delete(PathFor(clean));
        Logs.Info($"User {session.User.UserID} deleted FlyPatch script '{clean}'.");
        return new JObject() { ["success"] = true };
    }

    /// <summary>Prefix of a preview input value that refers to a large value the editor already sent (by fingerprint), to avoid re-uploading big images/videos on every preview.</summary>
    public const string CachedValuePrefix = "flypatch-cached:";

    /// <summary>Per-session cache of large raw input values the editor already sent, by fingerprint. Only the values used by the latest preview are kept.</summary>
    public static ConcurrentDictionary<string, ConcurrentDictionary<string, string>> UploadCache = new();

    /// <summary>Parsed media objects by fingerprint, so an unchanged image is only decoded once (Swarm caches the decode inside the object).</summary>
    public static ConcurrentDictionary<string, (MediaFile Media, long LastUsed)> MediaCache = new();

    /// <summary>Most parsed media objects kept in <see cref="MediaCache"/>.</summary>
    public const int MaxCachedMedia = 8;

    /// <summary>
    /// Swaps cached-value placeholders in the generate input for the real values, and stores newly sent large values.
    /// Returns the map of input path ("key" or "key.index") to fingerprint, or null if a placeholder refers to something the server no longer has.
    /// </summary>
    public static Dictionary<string, string> ResolveCachedValues(Session session, JObject genInput, JObject newFingerprints)
    {
        ConcurrentDictionary<string, string> cache = UploadCache.GetOrAdd(session.ID, _ => new());
        Dictionary<string, string> pathFingerprints = [];
        if (newFingerprints is not null)
        {
            foreach (JProperty prop in newFingerprints.Properties())
            {
                string path = prop.Name;
                string fingerprint = $"{prop.Value}";
                string key = path.Contains('.') ? path.BeforeLast('.') : path;
                JToken value = genInput[key];
                if (path.Contains('.') && value is JArray arr && int.TryParse(path.AfterLast('.'), out int index) && index < arr.Count)
                {
                    value = arr[index];
                }
                if (value is not null && value.Type == JTokenType.String)
                {
                    cache[fingerprint] = $"{value}";
                    pathFingerprints[path] = fingerprint;
                }
            }
        }
        string resolve(string path, JToken token)
        {
            string text = token.Type == JTokenType.String ? $"{token}" : null;
            if (text is null || !text.StartsWith(CachedValuePrefix))
            {
                return text;
            }
            string fingerprint = text[CachedValuePrefix.Length..];
            pathFingerprints[path] = fingerprint;
            return cache.TryGetValue(fingerprint, out string real) ? real : null;
        }
        foreach (JProperty prop in genInput.Properties().ToList())
        {
            if (prop.Value is JArray arr)
            {
                for (int i = 0; i < arr.Count; i++)
                {
                    if (arr[i].Type == JTokenType.String && $"{arr[i]}".StartsWith(CachedValuePrefix))
                    {
                        string real = resolve($"{prop.Name}.{i}", arr[i]);
                        if (real is null)
                        {
                            return null;
                        }
                        arr[i] = real;
                    }
                }
            }
            else if (prop.Value.Type == JTokenType.String && $"{prop.Value}".StartsWith(CachedValuePrefix))
            {
                string real = resolve(prop.Name, prop.Value);
                if (real is null)
                {
                    return null;
                }
                genInput[prop.Name] = real;
            }
        }
        HashSet<string> used = [.. pathFingerprints.Values];
        foreach (string fingerprint in cache.Keys)
        {
            if (!used.Contains(fingerprint))
            {
                cache.TryRemove(fingerprint, out _);
            }
        }
        return pathFingerprints;
    }

    /// <summary>Replaces freshly parsed media in the params with cached objects for the same fingerprint (keeping their decoded data), or caches the new ones.</summary>
    public static void ReuseParsedMedia(T2IParamInput input, Dictionary<string, string> pathFingerprints)
    {
        if (pathFingerprints is null || pathFingerprints.Count == 0)
        {
            return;
        }
        MediaFile reuse(string path, MediaFile media)
        {
            if (media is null || !pathFingerprints.TryGetValue(path, out string fingerprint))
            {
                return media;
            }
            long now = Environment.TickCount64;
            if (MediaCache.TryGetValue(fingerprint, out (MediaFile Media, long LastUsed) cached) && cached.Media.GetType() == media.GetType())
            {
                MediaCache[fingerprint] = (cached.Media, now);
                return cached.Media;
            }
            MediaCache[fingerprint] = (media, now);
            while (MediaCache.Count > MaxCachedMedia)
            {
                string oldest = MediaCache.OrderBy(p => p.Value.LastUsed).First().Key;
                MediaCache.TryRemove(oldest, out _);
            }
            return media;
        }
        Dictionary<string, object> values = input.InternalSet.ValuesInput;
        foreach ((string key, object value) in values.ToList())
        {
            if (value is MediaFile media)
            {
                values[key] = reuse(key, media);
            }
            else if (value is System.Collections.IList list)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i] is MediaFile item)
                    {
                        list[i] = reuse($"{key}.{i}", item);
                    }
                }
            }
        }
    }

    /// <summary>Base64-looking strings longer than this are replaced with a short placeholder in preview output (embedded images/videos: useless to show and slow to send).</summary>
    public const int MaxPreviewDataLength = 2000;

    /// <summary>Ordinary text (eg long prompts) is only replaced when longer than this, so it stays visible and copyable in the editor.</summary>
    public const int MaxPreviewTextLength = 50000;

    /// <summary>Returns a copy of a JSON token with very long strings replaced by a short placeholder like "&lt;base64 data, 11.2 MB&gt;".</summary>
    public static JToken StripLargeStrings(JToken token)
    {
        if (token is null)
        {
            return null;
        }
        if (token.Type == JTokenType.String)
        {
            string text = $"{token}";
            if (text.Length <= MaxPreviewDataLength)
            {
                return token.DeepClone();
            }
            bool looksLikeData = text.StartsWith("data:") || !text.Take(200).Any(c => c == ' ' || c == '\n');
            if (!looksLikeData && text.Length <= MaxPreviewTextLength)
            {
                return token.DeepClone();
            }
            System.Globalization.CultureInfo invariant = System.Globalization.CultureInfo.InvariantCulture;
            string size = text.Length >= 1024 * 1024 ? $"{(text.Length / (1024.0 * 1024.0)).ToString("0.0", invariant)} MB" : $"{(text.Length / 1024.0).ToString("0", invariant)} KB";
            string kind = looksLikeData ? "base64 data" : "long text";
            return new JValue($"<{kind}, {size} omitted>");
        }
        if (token is JObject obj)
        {
            JObject result = [];
            foreach (JProperty prop in obj.Properties())
            {
                result[prop.Name] = StripLargeStrings(prop.Value);
            }
            return result;
        }
        if (token is JArray arr)
        {
            JArray result = [];
            foreach (JToken item in arr)
            {
                result.Add(StripLargeStrings(item));
            }
            return result;
        }
        return token.DeepClone();
    }

    /// <summary>Matches the line number in a formatted FlyPatch error.</summary>
    public static readonly Regex ErrorLineMatcher = new(@"FlyPatch line (\d+)", RegexOptions.Compiled);

    [API.APIDescription("Generates the workflow for the given generation input, both without and with the given FlyPatch script, for the editor's workflow view. Gives just \"no_backend\": true while no ComfyUI backend is running.",
        "\"original\": {...}, \"patched\": {...}, \"created\": [ids], \"changed\": {id: [inputs with new values]}, \"rewired\": {id: [inputs with only new connections]},\"removed\": {id: node}, \"messages\": [...], \"line_nodes\": {\"line\": {\"affected\": [ids], \"referenced\": [ids]}}, \"spans\": {\"line:col\": [endCol, [ids]]},\"patch_error\": \"...\", \"error_line\": 0, \"original_error\": \"...\"")]
    public static async Task<JObject> FlyPatchPreview(Session session, JObject rawInput)
    {
        if (rawInput["input"] is not JObject genInput)
        {
            return new JObject() { ["error"] = "Missing 'input'." };
        }
        string script = $"{rawInput["script"]}";
        Dictionary<string, string> pathFingerprints = ResolveCachedValues(session, genInput, rawInput["new_fingerprints"] as JObject);
        if (pathFingerprints is null)
        {
            return new JObject() { ["need_full"] = true };
        }
        ComfyUIAPIAbstractBackend backend = ComfyUIBackendExtension.RunningComfyBackends.FirstOrDefault();
        if (backend is null)
        {
            // Not an error: the editor shows a 'waiting for ComfyUI' notice and asks again until a backend is running.
            return new JObject() { ["no_backend"] = true };
        }
        string format = backend.SupportedFeatures.Contains("folderbackslash") ? "\\" : "/";
        HashSet<string> features = [.. backend.SupportedFeatures];
        JObject result = [];
        (JObject original, string originalError, PatchRun originalRun) = GenerateWith(session, genInput, "", format, features, pathFingerprints);
        result["original"] = StripLargeStrings(original);
        result["original_markers"] = HookMarkersJson(originalRun, original);
        if (originalError is not null)
        {
            result["original_error"] = originalError;
        }
        (JObject patched, string patchedError, PatchRun run) = GenerateWith(session, genInput, script, format, features, pathFingerprints);
        if (patchedError is not null)
        {
            result["patch_error"] = patchedError;
            Match match = ErrorLineMatcher.Match(patchedError);
            result["error_line"] = run is not null && run.ErrorLine > 0 ? run.ErrorLine : (match.Success ? int.Parse(match.Groups[1].Value) : 0);
            if (run is not null)
            {
                patched = run.G.Workflow;
                result["partial"] = true;
            }
        }
        result["patched"] = StripLargeStrings(patched);
        if (run is not null)
        {
            result["created"] = new JArray(run.Created.Where(id => patched is not null && patched.ContainsKey(id)).ToArray());
            JObject changed = [];
            foreach ((string id, HashSet<string> inputs) in run.ChangedInputs)
            {
                changed[id] = new JArray(inputs.ToArray());
            }
            result["changed"] = changed;
            JObject rewired = [];
            foreach ((string id, HashSet<string> inputs) in run.RewiredInputs)
            {
                rewired[id] = new JArray(inputs.ToArray());
            }
            result["rewired"] = rewired;
            JObject removed = [];
            foreach ((string id, JObject node) in run.RemovedNodes)
            {
                removed[id] = StripLargeStrings(node);
            }
            result["removed"] = removed;
            result["messages"] = new JArray(run.Messages);
            JObject lineNodes = [];
            foreach (int line in run.LineAffected.Keys.Union(run.LineReferenced.Keys).Order())
            {
                HashSet<string> affected = run.LineAffected.GetValueOrDefault(line) ?? [];
                lineNodes[$"{line}"] = new JObject()
                {
                    ["affected"] = new JArray(affected.ToArray()),
                    ["referenced"] = new JArray((run.LineReferenced.GetValueOrDefault(line) ?? []).Where(id => !affected.Contains(id)).ToArray())
                };
            }
            result["line_nodes"] = lineNodes;
            result["node_names"] = NodeNames(run, patched);
            result["patched_markers"] = HookMarkersJson(run, patched);
            JObject spans = [];
            foreach ((string key, (int endCol, HashSet<string> ids)) in run.Spans)
            {
                spans[key] = new JArray(endCol, new JArray(ids.Where(id => patched is not null && patched.ContainsKey(id)).ToArray()));
            }
            result["spans"] = spans;
        }
        return result;
    }

    [API.APIDescription("Compares a ComfyUI workflow (API or saved UI format) with the workflow Swarm generates for the given input, and writes FlyPatch statements for the differences.",
        "\"format\": \"api|ui\", \"original_count\": 0, \"edited_count\": 0, \"matched_by_id\": 0, \"matched_by_structure\": 0, \"new_nodes\": [\"Class\"], \"removed_nodes\": [\"Class\"], \"statements\": [\"...\"], \"params\": [{\"node\", \"input\", \"param\", \"from\", \"to\", \"code\"}], \"notes\": [\"...\"], \"remaining\": [\"...\"], \"verify_error\": \"...\"")]
    public static async Task<JObject> FlyPatchDiffWorkflow(Session session, JObject rawInput)
    {
        if (rawInput["input"] is not JObject genInput)
        {
            return new JObject() { ["error"] = "Missing 'input'." };
        }
        JToken file = rawInput["workflow"];
        if (file is not null && file.Type == JTokenType.String)
        {
            try
            {
                file = JToken.Parse($"{file}");
            }
            catch (Exception ex)
            {
                return new JObject() { ["error"] = $"That file isn't valid JSON: {ex.Message}" };
            }
        }
        Dictionary<string, string> pathFingerprints = ResolveCachedValues(session, genInput, rawInput["new_fingerprints"] as JObject);
        if (pathFingerprints is null)
        {
            return new JObject() { ["need_full"] = true };
        }
        ComfyUIAPIAbstractBackend backend = ComfyUIBackendExtension.RunningComfyBackends.FirstOrDefault();
        if (backend is null)
        {
            return new JObject() { ["error"] = "Diffing a workflow needs a running local ComfyUI backend." };
        }
        ObjectInfo info = ObjectInfo.Current();
        List<string> notes = [];
        JObject edited;
        string format;
        try
        {
            edited = Diff.WorkflowFormat.ToApi(file, info, notes, out format);
        }
        catch (Lang.FlyPatchException ex)
        {
            return new JObject() { ["error"] = $"Couldn't read the workflow: {ex.Message}" };
        }
        string pathFormat = backend.SupportedFeatures.Contains("folderbackslash") ? "\\" : "/";
        HashSet<string> features = [.. backend.SupportedFeatures];
        (JObject original, string originalError, PatchRun originalRun) = GenerateWith(session, genInput, "", pathFormat, features, pathFingerprints);
        if (original is null)
        {
            return new JObject() { ["error"] = $"Couldn't generate Swarm's workflow to compare with: {originalError}" };
        }
        Func<string, string, JToken, string> paramOf = SwarmParamLookup(originalRun);
        Diff.WorkflowDiff diff = new() { Original = original, Edited = edited, Info = info, ParamOf = paramOf };
        if (rawInput["names"] is JArray names)
        {
            diff.TakenNames.UnionWith(names.Select(n => $"{n}"));
        }
        diff.Match();
        diff.Generate();
        notes.AddRange(diff.Notes.Distinct());
        JObject result = new()
        {
            ["format"] = format,
            ["original_count"] = original.Count,
            ["edited_count"] = edited.Count,
            ["matched_by_id"] = diff.MatchedById,
            ["matched_by_structure"] = diff.MatchedByStructure,
            ["new_nodes"] = new JArray(diff.NewNodes.Select(id => Diff.WorkflowDiff.ClassOf(edited, id)).ToArray()),
            ["removed_nodes"] = new JArray(diff.RemovedNodes.Select(id => Diff.WorkflowDiff.ClassOf(original, id)).ToArray()),
            ["statements"] = new JArray(diff.Statements.ToArray()),
            ["params"] = new JArray(diff.ParamChanges.ToArray()),
            ["notes"] = new JArray(notes.ToArray())
        };
        // Check the result: apply the generated patch and compare again.
        JObject patched = original;
        if (diff.Statements.Count > 0)
        {
            (patched, string patchError, PatchRun _) = GenerateWith(session, genInput, Diff.WorkflowDiff.Compose(diff.Statements), pathFormat, features, pathFingerprints);
            if (patched is null)
            {
                result["verify_error"] = patchError;
                return result;
            }
        }
        result["remaining"] = new JArray(Diff.WorkflowDiff.Remaining(patched, edited, info, paramOf).Take(20).ToArray());
        return result;
    }

    /// <summary>File extensions dropped when comparing model names with parameter values.</summary>
    public static readonly string[] ModelExtensions = [".safetensors", ".ckpt", ".pt", ".pth", ".bin", ".gguf", ".sft"];

    /// <summary>A comparable form of a value for spotting Swarm parameter values in a workflow: lowercased text with '/' and no model extension, or an invariant number. Null for values too common or too large to tell anything.</summary>
    public static string ComparableValue(object value)
    {
        switch (value)
        {
            case T2IModel model:
                return ComparableValue(model.Name);
            case JValue json:
                return ComparableValue(json.Value);
            case string text:
                {
                    if (text.Length == 0 || text.Length > MaxPreviewTextLength)
                    {
                        return null;
                    }
                    string clean = text.Trim().Replace('\\', '/').ToLowerFast();
                    foreach (string ext in ModelExtensions)
                    {
                        if (clean.EndsWith(ext))
                        {
                            clean = clean[..^ext.Length];
                            break;
                        }
                    }
                    return "s:" + clean;
                }
            case long or int or double or float or decimal:
                {
                    double number = Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);
                    if (number == 0 || number == 1 || number == -1)
                    {
                        return null;
                    }
                    return "n:" + number.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
                }
        }
        return null;
    }

    /// <summary>
    /// Builds the lookup that says which original workflow values come from Swarm parameters (so a diff doesn't freeze them into the patch):
    /// seeds by input name, the prompt nodes by where 'on pre_sample' found the conditioning, and anything equal to a parameter's value.
    /// </summary>
    public static Func<string, string, JToken, string> SwarmParamLookup(PatchRun run)
    {
        Dictionary<string, string> byValue = [];
        Dictionary<string, string> promptNodes = [];
        if (run?.G?.UserInput is T2IParamInput userInput)
        {
            foreach ((string key, object value) in userInput.InternalSet.ValuesInput)
            {
                string comparable = ComparableValue(value);
                if (comparable is not null)
                {
                    byValue.TryAdd(comparable, key);
                }
            }
        }
        if (run is not null)
        {
            foreach ((string id, List<JObject> markers) in run.HookMarkers)
            {
                foreach (JObject marker in markers)
                {
                    if ($"{marker["hook"]}" == "pre_sample" && $"{marker["slot"]}" is "positive" or "negative")
                    {
                        promptNodes[id] = $"{marker["slot"]}" == "positive" ? "prompt" : "negativeprompt";
                    }
                }
            }
        }
        return (id, input, value) =>
        {
            string lower = input.ToLowerFast();
            if (lower == "seed" || lower == "noise_seed")
            {
                return "seed";
            }
            if (value?.Type == JTokenType.String && promptNodes.TryGetValue(id, out string promptParam))
            {
                return promptParam;
            }
            string comparable = ComparableValue(value);
            return comparable is not null && byValue.TryGetValue(comparable, out string param) ? param : null;
        };
    }

    /// <summary>The run's hook markers (which node each hook's slots point at) for nodes still in the workflow, eg {"4": [{"hook": "model", "slot": "model", "output": 0}]}.</summary>
    public static JObject HookMarkersJson(PatchRun run, JObject workflow)
    {
        JObject result = [];
        if (run is null)
        {
            return result;
        }
        foreach ((string id, List<JObject> markers) in run.HookMarkers)
        {
            if (workflow is not null && workflow.ContainsKey(id))
            {
                result[id] = new JArray(markers.ToArray());
            }
        }
        return result;
    }

    /// <summary>Maps node IDs (still in the workflow) to every name the patch gave them, with their block context, eg {"101": ["for dec: tiled ="], "8": ["for dec"]}.</summary>
    public static JObject NodeNames(PatchRun run, JObject workflow)
    {
        JObject result = [];
        foreach ((string id, List<string> labels) in run.NodeLabels)
        {
            if (workflow is not null && workflow.ContainsKey(id))
            {
                result[id] = new JArray(labels.ToArray());
            }
        }
        return result;
    }

    /// <summary>Generates a workflow with the given script override (empty for no patch). Returns the workflow, or an error message, plus the captured run (if any).</summary>
    public static (JObject, string, PatchRun) GenerateWith(Session session, JObject genInput, string script, string format, HashSet<string> features, Dictionary<string, string> pathFingerprints)
    {
        List<PatchRun> captured = [];
        string oldScript = FlyPatchExtension.ScriptOverride.Value;
        List<PatchRun> oldCapture = FlyPatchExtension.Capture.Value;
        FlyPatchExtension.ScriptOverride.Value = script;
        FlyPatchExtension.Capture.Value = captured;
        try
        {
            T2IParamInput input = T2IAPI.RequestToParams(session, (JObject)genInput.DeepClone());
            ReuseParsedMedia(input, pathFingerprints);
            input.ApplySpecialLogic();
            input.ApplyLateSpecialLogic();
            string flow = ComfyUIAPIAbstractBackend.CreateWorkflow(input, w => w, format, features: features);
            return (flow.ParseToJson(), null, captured.LastOrDefault());
        }
        catch (SwarmReadableErrorException ex)
        {
            return (null, ex.Message, captured.LastOrDefault());
        }
        catch (Exception ex)
        {
            Logs.Debug($"FlyPatch preview failed: {ex.ReadableString()}");
            return (null, $"Workflow generation failed: {ex.Message}", captured.LastOrDefault());
        }
        finally
        {
            FlyPatchExtension.ScriptOverride.Value = oldScript;
            FlyPatchExtension.Capture.Value = oldCapture;
        }
    }

    /// <summary>Most dropdown options sent per input, to keep the node info response reasonably small.</summary>
    public const int MaxOptions = 400;

    [API.APIDescription("Gets compact ComfyUI node info for the FlyPatch editor's autocomplete and workflow view.",
        "\"classes\": {\"Class\": {\"i\": [[name, type, required, options-or-null, default?]], \"o\": [[name, type]], \"c\": \"category\"}}")]
    public static async Task<JObject> FlyPatchNodeInfo(Session session)
    {
        ObjectInfo info = ObjectInfo.Current();
        JObject classes = [];
        foreach (string className in info.Raw.Keys.Order())
        {
            NodeDef def = info.Get(className);
            JArray inputs = [];
            foreach (InputDef input in def.InputList)
            {
                JArray entry = [input.Name, input.Type, input.Required ? 1 : 0];
                entry.Add(input.Options is not null && input.Options.Count > 0 ? new JArray(input.Options.Take(MaxOptions).ToArray()) : null);
                if (input.Default is not null && !input.IsLinkType)
                {
                    entry.Add(input.Default.DeepClone());
                }
                inputs.Add(entry);
            }
            JArray outputs = [];
            for (int i = 0; i < def.OutputTypes.Count; i++)
            {
                outputs.Add(new JArray(def.OutputNames[i], def.OutputTypes[i]));
            }
            classes[className] = new JObject() { ["i"] = inputs, ["o"] = outputs, ["c"] = $"{info.Raw[className]["category"]}" };
        }
        return new JObject() { ["available"] = info.Available, ["classes"] = classes };
    }
}
