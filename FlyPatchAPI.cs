using System.IO;
using System.Text.RegularExpressions;
using FlyPatch.Runtime;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Builtin_ComfyUIBackend;
using SwarmUI.Core;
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

    /// <summary>Matches the line number in a formatted FlyPatch error.</summary>
    public static readonly Regex ErrorLineMatcher = new(@"FlyPatch line (\d+)", RegexOptions.Compiled);

    [API.APIDescription("Generates the workflow for the given generation input, both without and with the given FlyPatch script, for the editor's workflow view.",
        "\"original\": {...}, \"patched\": {...}, \"created\": [ids], \"changed\": {id: [inputs]}, \"removed\": {id: node}, \"messages\": [...], \"line_nodes\": {\"line\": {\"affected\": [ids], \"referenced\": [ids]}}, \"patch_error\": \"...\", \"error_line\": 0, \"original_error\": \"...\"")]
    public static async Task<JObject> FlyPatchPreview(Session session, JObject rawInput)
    {
        if (rawInput["input"] is not JObject genInput)
        {
            return new JObject() { ["error"] = "Missing 'input'." };
        }
        string script = $"{rawInput["script"]}";
        ComfyUIAPIAbstractBackend backend = ComfyUIBackendExtension.RunningComfyBackends.FirstOrDefault();
        if (backend is null)
        {
            return new JObject() { ["error"] = "The workflow preview needs a running local ComfyUI backend." };
        }
        string format = backend.SupportedFeatures.Contains("folderbackslash") ? "\\" : "/";
        HashSet<string> features = [.. backend.SupportedFeatures];
        JObject result = [];
        (JObject original, string originalError, _) = GenerateWith(session, genInput, "", format, features);
        result["original"] = original;
        if (originalError is not null)
        {
            result["original_error"] = originalError;
        }
        (JObject patched, string patchedError, PatchRun run) = GenerateWith(session, genInput, script, format, features);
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
        result["patched"] = patched;
        if (run is not null)
        {
            result["created"] = new JArray(run.Created.Where(id => patched is not null && patched.ContainsKey(id)).ToArray());
            JObject changed = [];
            foreach ((string id, HashSet<string> inputs) in run.ChangedInputs)
            {
                changed[id] = new JArray(inputs.ToArray());
            }
            result["changed"] = changed;
            JObject removed = [];
            foreach ((string id, JObject node) in run.RemovedNodes)
            {
                removed[id] = node;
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
        }
        return result;
    }

    /// <summary>Generates a workflow with the given script override (empty for no patch). Returns the workflow, or an error message, plus the captured run (if any).</summary>
    public static (JObject, string, PatchRun) GenerateWith(Session session, JObject genInput, string script, string format, HashSet<string> features)
    {
        List<PatchRun> captured = [];
        string oldScript = FlyPatchExtension.ScriptOverride.Value;
        List<PatchRun> oldCapture = FlyPatchExtension.Capture.Value;
        FlyPatchExtension.ScriptOverride.Value = script;
        FlyPatchExtension.Capture.Value = captured;
        try
        {
            T2IParamInput input = T2IAPI.RequestToParams(session, (JObject)genInput.DeepClone());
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
