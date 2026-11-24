using System.IO;
using System.Text.RegularExpressions;
using FreneticUtilities.FreneticExtensions;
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
[API.APIClass("API routes for the FlyPatch extension's script editor: saved scripts, workflow previews, workflow diffs and node info.")]
public static class FlyPatchAPI
{
    /// <summary>File extension for saved patch scripts.</summary>
    public const string FileExtension = ".flyp";

    /// <summary>Folder that holds the shared patch scripts: every user can read them, but nobody saves there from the editor (put files there by hand).</summary>
    public static string PatchDir => Utilities.CombinePathWithAbsolute(Program.DataDir, "FlyPatch");

    /// <summary>Subfolder of <see cref="PatchDir"/> with one folder of saved scripts per user. It is never listed or read as shared scripts.</summary>
    public const string UsersFolder = "Users";

    /// <summary>
    /// The folders of scripts that come with FlyPatch, inside the extension: 'builtin' (ready-to-use scripts) and 'examples' (small scripts that
    /// show the language). A script's name starts with its folder (eg "builtin/upscale/latent upscale", "examples/03 upscale"). They're read-only;
    /// saving one makes the user's own copy, which is used instead from then on.
    /// </summary>
    public static readonly string[] BundledFolders = ["builtin", "examples"];

    /// <summary>The extension's own folder (holding <see cref="BundledFolders"/>), set when the extension loads (null before).</summary>
    public static string ExtensionDir;

    /// <summary>The permission needed for saved scripts (the same one as for using patches).</summary>
    public static PermInfo ScriptPermission => ComfyUIBackendExtension.PermDynamicCustomWorkflows;

    /// <summary>The permission needed for routes that return generated workflows or ComfyUI node info, which core also keeps behind 'ComfyUI Direct Calls' (ComfyGetGeneratedWorkflow, the object_info proxy).</summary>
    public static PermInfo WorkflowPermission => ComfyUIBackendExtension.PermDirectCalls;

    /// <summary>Registers the API routes.</summary>
    public static void Register()
    {
        API.RegisterAPICall(FlyPatchListScripts, false, ScriptPermission);
        API.RegisterAPICall(FlyPatchLoadScript, false, ScriptPermission);
        API.RegisterAPICall(FlyPatchSaveScript, true, ScriptPermission);
        API.RegisterAPICall(FlyPatchDeleteScript, true, ScriptPermission);
        API.RegisterAPICall(FlyPatchPreview, false, WorkflowPermission);
        API.RegisterAPICall(FlyPatchNodeInfo, false, WorkflowPermission);
        API.RegisterAPICall(FlyPatchDiffWorkflow, false, WorkflowPermission);
        API.RegisterAPICall(FlyPatchMissingNodes, false, WorkflowPermission);
        API.RegisterAPICall(FlyPatchInstallNodes, true, InstallPermission);
    }

    /// <summary>
    /// The permission needed to install node packs named by scripts. Installing runs third-party code from any repository a script names, so this is
    /// Swarm's 'Manage Extensions' (admins by default), not 'Install New Features' (which only covers Swarm's own list of known packs).
    /// </summary>
    public static PermInfo InstallPermission => Permissions.ManageExtensions;

    /// <summary>The node classes a script uses that the running ComfyUI backends don't have, as [{node, source}] (source: the repository a 'require node ... from' line names, or null). Empty while no node info is available.</summary>
    public static JArray MissingNodes(string script)
    {
        ObjectInfo info = ObjectInfo.Current();
        JArray missing = [];
        if (!info.Available)
        {
            return missing;
        }
        foreach ((string node, string source) in Lang.NodeSources.Find(script))
        {
            if (!info.HasClass(node))
            {
                missing.Add(new JObject() { ["node"] = node, ["source"] = source });
            }
        }
        return missing;
    }

    /// <summary>The choices of a script's 'param name = default in Node.input' lines, as {name: [choices]}, read from the running ComfyUI backends' node info. Params whose node or list isn't known are left out (as is everything, for a script that doesn't parse).</summary>
    public static JObject ParamChoices(string script, ObjectInfo info)
    {
        JObject result = [];
        Lang.Script parsed;
        try
        {
            parsed = Lang.Parser.ParseSource(script ?? "");
        }
        catch (Lang.FlyPatchException)
        {
            return result;
        }
        foreach (Lang.ParamStmt param in parsed.Statements.OfType<Lang.ParamStmt>())
        {
            List<string> options = param.ChoicesClass is null ? null : info.Get(param.ChoicesClass)?.Inputs.GetValueOrDefault(param.ChoicesInput)?.Options;
            if (options is not null && options.Count > 0)
            {
                result[param.Name] = new JArray(options.ToArray());
            }
        }
        return result;
    }

    /// <summary>
    /// The models a script asks for with model(...) (names written out) that aren't installed, as [{names, folder, from, download}]. 'download' is
    /// {url, type, name} for Swarm's model downloader, when 'from' links straight to a .safetensors or .gguf file and the folder is one Swarm
    /// downloads into (eg loras), else null. Calls whose list can't be told without running (no folder:, and not the value of a known node input) are skipped.
    /// </summary>
    public static JArray MissingModels(string script)
    {
        ObjectInfo info = ObjectInfo.Current();
        JArray missing = [];
        HashSet<string> seen = [];
        foreach (Lang.ModelUse use in Lang.ModelSources.Find(script))
        {
            List<string> options = use.Class is null ? null : info.Get(use.Class)?.Inputs.GetValueOrDefault(use.Input)?.Options;
            bool known = false;
            bool found = false;
            if (options is not null && options.Count > 0)
            {
                known = true;
                found = ModelResolver.AnyMatch(use.Names, options);
            }
            if (!found && use.Folder is not null)
            {
                try
                {
                    found = ModelResolver.AnyMatch(use.Names, ModelResolver.ListFolder(use.Folder, "/"));
                    known = true;
                }
                catch (Lang.FlyPatchException)
                {
                    // A bad folder name: the script's own error says so when it runs.
                }
            }
            if (!known || found || !seen.Add(string.Join("\n", use.Names) + "\n" + use.Folder))
            {
                continue;
            }
            missing.Add(new JObject()
            {
                ["names"] = new JArray(use.Names.ToArray()),
                ["folder"] = use.Folder,
                ["from"] = CleanLink(use.From),
                ["download"] = DownloadFor(use)
            });
        }
        return missing;
    }

    /// <summary>The custom_nodes folder of the first running ComfyUI that Swarm starts itself (for installing a node pack by hand), or null.</summary>
    public static string NodeFolder()
    {
        try
        {
            ComfyUISelfStartBackend backend = Program.Backends.RunningBackendsOfType<ComfyUISelfStartBackend>().FirstOrDefault();
            if (backend is null || string.IsNullOrWhiteSpace(backend.Settings?.StartScript))
            {
                return null;
            }
            return Path.GetFullPath(Path.Combine(backend.ComfyPathBase, "custom_nodes"));
        }
        catch (Exception ex)
        {
            Logs.Debug($"FlyPatch: couldn't tell ComfyUI's custom_nodes folder: {ex.Message}");
            return null;
        }
    }

    /// <summary>A from: link to show: an http(s) URL, trimmed, or null.</summary>
    public static string CleanLink(string url)
    {
        url = url?.Trim();
        if (string.IsNullOrEmpty(url) || !(url.StartsWith("https://") || url.StartsWith("http://")) || url.Any(char.IsWhiteSpace))
        {
            return null;
        }
        return url;
    }

    /// <summary>What Swarm's model downloader needs to fetch a missing model ({url, type, name}), or null when its from: isn't a direct .safetensors/.gguf link or Swarm doesn't download into its folder.</summary>
    public static JObject DownloadFor(Lang.ModelUse use)
    {
        string url = CleanLink(use.From);
        string folder = use.Folder?.Replace('\\', '/').Trim().TrimEnd('/');
        if (url is null || folder is null || !ModelResolver.FolderNameMatcher.IsMatch(folder)
            || !ModelResolver.FolderToSwarmSet.TryGetValue(folder.Before('/').ToLowerFast(), out string type) || !Program.T2IModelSets.ContainsKey(type))
        {
            return null;
        }
        // 'loras/Civit/H3' downloads into that subfolder. Swarm's downloader turns spaces into '_', which would put it outside the folder the script searches.
        string subfolder = folder.Contains('/') ? folder.After('/') + "/" : "";
        if (subfolder.Contains(' '))
        {
            return null;
        }
        // Hugging Face page links ('/blob/') show the file; the download is at '/resolve/'.
        if (url.StartsWith("https://huggingface.co/") && url.Contains("/blob/"))
        {
            url = url.Replace("/blob/", "/resolve/");
        }
        string path = url.Before('#').Before('?');
        string file = path.AfterLast('/');
        string extension = file.AfterLast('.').ToLowerFast();
        if (!file.Contains('.') || (extension != "safetensors" && extension != "gguf"))
        {
            return null;
        }
        return new JObject() { ["url"] = url, ["type"] = type, ["name"] = subfolder + file.BeforeLast('.') };
    }

    /// <summary>What's wrong with running a script on the given model (by name, as the Generate tab's Model parameter holds it), per its 'require model_class' lines, or null when it fits or can't be told.</summary>
    public static string ModelClassMismatch(string script, string modelName)
    {
        List<string> wanted = Lang.NodeSources.FindModelClasses(script);
        if (wanted.Count == 0 || string.IsNullOrWhiteSpace(modelName))
        {
            return null;
        }
        return ModelClassCheck.Mismatch(wanted, Program.MainSDModels.GetModel(modelName.Trim()));
    }

    [API.APIDescription("Lists what a FlyPatch script needs that isn't there: node classes the running ComfyUI backends don't have (with the repository its 'require node ... from' lines name for each), models its model(...) calls ask for that aren't installed, and whether the selected model fits its 'require model_class' lines. Also gives the choices of its 'param ... in Node.input' settings.",
        "\"available\": true, \"missing\": [{\"node\": \"Class\", \"source\": \"https://github.com/owner/repo or null\"}], \"missing_models\": [{\"names\": [\"name\"], \"folder\": \"loras or null\", \"from\": \"https://... or null\", \"download\": {\"url\", \"type\", \"name\"} or null}], \"model_class\": \"what's wrong, or null\", \"param_choices\": {\"param\": [\"choice\"]}, \"node_folder\": \"... or null\"")]
    public static async Task<JObject> FlyPatchMissingNodes(Session session,
        [API.APIParameter("The script text.")] string script,
        [API.APIParameter("The selected model (the Generate tab's Model parameter), to check against the script's 'require model_class' lines. Optional.")] string model = "")
    {
        return new JObject()
        {
            ["available"] = ObjectInfo.Current().Available,
            ["missing"] = MissingNodes(script),
            ["missing_models"] = MissingModels(script),
            ["model_class"] = ModelClassMismatch(script, model),
            ["param_choices"] = ParamChoices(script, ObjectInfo.Current()),
            ["node_folder"] = NodeFolder()
        };
    }

    [API.APIDescription("Installs the ComfyUI node pack at the given repository (as named by a script's 'require node ... from' line) with Swarm's node installer, which clones it, installs its requirements and restarts the ComfyUI backends. Needs a ComfyUI Self-Start backend.",
        "\"success\": true")]
    public static async Task<JObject> FlyPatchInstallNodes(Session session,
        [API.APIParameter("The node pack's repository: an https://host/owner/repo URL.")] string url)
    {
        string clean = Lang.NodeSources.CleanRepoUrl(url);
        if (clean is null)
        {
            return new JObject() { ["error"] = "That isn't a node pack repository URL FlyPatch can install (expected https://host/owner/repo)." };
        }
        // Swarm's installer clones into DLNodes/<repo name>, and skips the clone when that folder is already there.
        string target = Path.GetFullPath(Path.Combine(ComfyUIBackendExtension.Folder, "DLNodes", clean.AfterLast('/')));
        // The same steps and lock as Swarm's ComfyInstallFeatures, which only takes packs from Swarm's list of installable features: a script's
        // packs don't belong in that list.
        await ComfyUIWebAPI.MultiInstallLock.WaitAsync(Program.GlobalProgramCancel);
        try
        {
            ComfyUISelfStartBackend backend = Program.Backends.RunningBackendsOfType<ComfyUISelfStartBackend>().FirstOrDefault();
            if (backend is null)
            {
                Logs.Warning($"FlyPatch: user {session.User.UserID} asked to install {clean}, but there are no running ComfyUI Self-Start backends.");
                return new JObject() { ["error"] = "Can't install node packs: this Swarm server has no running ComfyUI Self-Start backend." };
            }
            if (Directory.Exists(target))
            {
                Logs.Warning($"FlyPatch: user {session.User.UserID} asked to install {clean}, but '{target}' is already there and ComfyUI doesn't have its nodes.");
                return new JObject() { ["error"] = $"The node pack is already downloaded (in {target}), but ComfyUI didn't load its nodes. ComfyUI's log (Server -> Logs, or the console window) says why, often a missing Python package. Fix that, or delete that folder and press Install again." };
            }
            Logs.Info($"User {session.User.UserID} is installing the ComfyUI node pack {clean} for a FlyPatch script.");
            // Null if it didn't restart the backends itself, which it only does around installing a pack's requirements.
            ComfyUISelfStartBackend[] restarted = await backend.EnsureNodeRepo(clean);
            if (!Directory.Exists(target))
            {
                Logs.Warning($"FlyPatch: installing {clean} didn't create '{target}': the git clone failed. The ComfyUI backend's load status in the debug log has git's message.");
                return new JObject() { ["error"] = $"Swarm couldn't download the node pack: cloning {clean} failed. Check that git is installed and works from the command line, and that the server can reach that site. Or clone it yourself into {Path.GetDirectoryName(target)} and restart." };
            }
            if (restarted is null)
            {
                _ = Utilities.RunCheckedTask(ComfyUIBackendExtension.RestartAllComfyBackends);
            }
            return new JObject() { ["success"] = true };
        }
        finally
        {
            ComfyUIWebAPI.MultiInstallLock.Release();
        }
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

    /// <summary>Folder that holds the given user's own saved scripts (where saving always goes).</summary>
    public static string UserDir(Session session)
    {
        string userFolder = Utilities.StrictFilenameClean(session.User.UserID).Replace('/', '_');
        return Path.Combine(PatchDir, UsersFolder, string.IsNullOrWhiteSpace(userFolder) ? "_" : userFolder);
    }

    /// <summary>File path of a cleaned script name in the user's own folder (whether or not it exists).</summary>
    public static string UserPathFor(Session session, string cleanName)
    {
        return Path.Combine(UserDir(session), cleanName + FileExtension);
    }

    /// <summary>File path of a cleaned script name among the shared scripts, or null for names inside the per-user area (other users' scripts).</summary>
    public static string SharedPathFor(string cleanName)
    {
        if (cleanName.Split('/')[0].Equals(UsersFolder, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return Path.Combine(PatchDir, cleanName + FileExtension);
    }

    /// <summary>File path of a cleaned script name among the scripts that come with FlyPatch (see <see cref="BundledFolders"/>), or null for other names.</summary>
    public static string BundledPathFor(string cleanName)
    {
        if (ExtensionDir is null)
        {
            return null;
        }
        foreach (string folder in BundledFolders)
        {
            if (cleanName.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase))
            {
                return Path.Combine(ExtensionDir, folder, cleanName[(folder.Length + 1)..] + FileExtension);
            }
        }
        return null;
    }

    /// <summary>The file of a saved script the user can read: their own if there is one, otherwise a shared one, otherwise one that comes with FlyPatch, or null.</summary>
    public static string FindScript(Session session, string cleanName)
    {
        foreach (string path in new[] { UserPathFor(session, cleanName), SharedPathFor(cleanName), BundledPathFor(cleanName) })
        {
            if (path is not null && File.Exists(path))
            {
                return path;
            }
        }
        return null;
    }

    /// <summary>Adds the names of the scripts saved under a folder (relative, with '/' and no extension, after <paramref name="prefix"/>), skipping the per-user area when listing the shared folder.</summary>
    public static void AddScriptNames(string dir, HashSet<string> names, bool isShared, string prefix = "")
    {
        if (dir is null || !Directory.Exists(dir))
        {
            return;
        }
        foreach (string file in Directory.EnumerateFiles(dir, "*" + FileExtension, SearchOption.AllDirectories))
        {
            string name = prefix + Path.GetRelativePath(dir, file).Replace('\\', '/')[..^FileExtension.Length];
            if (!isShared || SharedPathFor(name) is not null)
            {
                names.Add(name);
            }
        }
    }

    /// <summary>Adds the names of the scripts that come with FlyPatch (see <see cref="BundledFolders"/>).</summary>
    public static void AddBundledNames(HashSet<string> names)
    {
        if (ExtensionDir is null)
        {
            return;
        }
        foreach (string folder in BundledFolders)
        {
            AddScriptNames(Path.Combine(ExtensionDir, folder), names, false, folder + "/");
        }
    }

    [API.APIDescription("Lists the saved FlyPatch scripts the user can load: their own, the shared ones and the ones that come with FlyPatch (builtin/ and examples/).", "\"scripts\": [\"name\", \"folder/name\"]")]
    public static async Task<JObject> FlyPatchListScripts(Session session)
    {
        HashSet<string> names = [];
        AddScriptNames(UserDir(session), names, false);
        AddScriptNames(PatchDir, names, true);
        AddBundledNames(names);
        return new JObject() { ["scripts"] = new JArray(names.Order().ToArray()) };
    }

    [API.APIDescription("Loads a saved FlyPatch script: the user's own one of that name, or else a shared one, or else one that comes with FlyPatch.", "\"name\": \"name\", \"script\": \"...\"")]
    public static async Task<JObject> FlyPatchLoadScript(Session session,
        [API.APIParameter("The script name, as given by FlyPatchListScripts.")] string name)
    {
        string clean = CleanName(name);
        string path = clean is null ? null : FindScript(session, clean);
        if (path is null)
        {
            return new JObject() { ["error"] = $"No saved FlyPatch script named '{name}'." };
        }
        return new JObject() { ["name"] = clean, ["script"] = await File.ReadAllTextAsync(path) };
    }

    [API.APIDescription("Saves a FlyPatch script into the user's own scripts (saving under a shared script's name makes the user's own copy, which is loaded instead from then on).", "\"success\": true, \"name\": \"name\"")]
    public static async Task<JObject> FlyPatchSaveScript(Session session,
        [API.APIParameter("The script name. Use '/' for subfolders.")] string name,
        [API.APIParameter("The script text.")] string script,
        [API.APIParameter("If false, fail when a script with that name already exists (the user's own or a shared one).")] bool overwrite = true)
    {
        string clean = CleanName(name);
        if (clean is null)
        {
            return new JObject() { ["error"] = "Please give the script a name." };
        }
        if (!overwrite && FindScript(session, clean) is not null)
        {
            return new JObject() { ["error"] = $"A script named '{clean}' already exists." };
        }
        string path = UserPathFor(session, clean);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        await File.WriteAllTextAsync(path, script ?? "");
        Logs.Info($"User {session.User.UserID} saved FlyPatch script '{clean}'.");
        return new JObject() { ["success"] = true, ["name"] = clean };
    }

    [API.APIDescription("Deletes one of the user's own saved FlyPatch scripts (shared scripts and the ones that come with FlyPatch can't be deleted here).", "\"success\": true")]
    public static async Task<JObject> FlyPatchDeleteScript(Session session,
        [API.APIParameter("The script name.")] string name)
    {
        string clean = CleanName(name);
        string path = clean is null ? null : UserPathFor(session, clean);
        if (path is null || !File.Exists(path))
        {
            if (clean is not null && FindScript(session, clean) is not null)
            {
                return new JObject() { ["error"] = $"'{clean}' is a shared script or one that comes with FlyPatch; only scripts you saved yourself can be deleted here." };
            }
            return new JObject() { ["error"] = $"No saved FlyPatch script named '{name}'." };
        }
        File.Delete(path);
        Logs.Info($"User {session.User.UserID} deleted FlyPatch script '{clean}'.");
        return new JObject() { ["success"] = true };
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
        // Without a backend this isn't an error: the editor shows a 'waiting for ComfyUI' notice and asks again until a backend is running.
        GenerateRequest request = GenerateRequest.From(session, rawInput, false, out JObject failure);
        if (request is null)
        {
            return failure;
        }
        string script = $"{rawInput["script"]}";
        JObject result = [];
        (JObject original, string originalError, PatchRun originalRun) = request.Generate("");
        result["original"] = StripLargeStrings(original);
        result["original_markers"] = NodeMapJson(originalRun?.HookMarkers, original ?? []);
        if (originalError is not null)
        {
            result["original_error"] = originalError;
        }
        (JObject patched, string patchedError, PatchRun run) = request.Generate(script);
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
            result["changed"] = NodeMapJson(run.ChangedInputs, null);
            result["rewired"] = NodeMapJson(run.RewiredInputs, null);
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
            result["node_names"] = NodeMapJson(run.NodeLabels, patched ?? []);
            result["patched_markers"] = NodeMapJson(run.HookMarkers, patched ?? []);
            JObject spans = [];
            foreach ((string key, (int endCol, HashSet<string> ids)) in run.Spans)
            {
                spans[key] = new JArray(endCol, new JArray(ids.Where(id => patched is not null && patched.ContainsKey(id)).ToArray()));
            }
            result["spans"] = spans;
        }
        result["missing_nodes"] = MissingNodes(script);
        result["missing_models"] = MissingModels(script);
        result["node_folder"] = NodeFolder();
        return result;
    }

    [API.APIDescription("Compares a ComfyUI workflow (API or saved UI format) with the workflow Swarm generates for the given input, and writes FlyPatch statements for the differences.",
        "\"format\": \"api|ui\", \"original_count\": 0, \"edited_count\": 0, \"matched_by_id\": 0, \"matched_by_structure\": 0, \"new_nodes\": [\"Class\"], \"removed_nodes\": [\"Class\"], \"statements\": [\"...\"], \"params\": [{\"node\", \"input\", \"param\", \"from\", \"to\", \"code\"}], \"notes\": [\"...\"], \"remaining\": [\"...\"], \"verify_error\": \"...\"")]
    public static async Task<JObject> FlyPatchDiffWorkflow(Session session, JObject rawInput)
    {
        GenerateRequest request = GenerateRequest.From(session, rawInput, true, out JObject failure);
        if (request is null)
        {
            return failure;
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
        (JObject original, string originalError, PatchRun originalRun) = request.Generate("");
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
            (patched, string patchError, PatchRun _) = request.Generate(Diff.WorkflowDiff.Compose(diff.Statements));
            if (patched is null)
            {
                result["verify_error"] = patchError;
                return result;
            }
        }
        result["remaining"] = new JArray(Diff.WorkflowDiff.Remaining(patched, edited, info, paramOf).Take(20).ToArray());
        return result;
    }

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
                    string ext = clean.AfterLast('.');
                    if (clean.Contains('.') && (T2IModel.NativelySupportedModelExtensions.Contains(ext) || T2IModel.LegacyModelExtensions.Contains(ext)))
                    {
                        clean = clean.BeforeLast('.');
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

    /// <summary>
    /// A per-node map from a run as JSON, eg the hook markers {"4": [{"hook": "model", "slot": "model", "output": 0}]} or node names {"101": ["for dec: tiled ="]}.
    /// Keeps only nodes still in <paramref name="workflow"/> (all nodes when it's null). Empty for a null map (no run).
    /// </summary>
    public static JObject NodeMapJson<TItems>(Dictionary<string, TItems> map, JObject workflow) where TItems : IEnumerable<object>
    {
        JObject result = [];
        if (map is null)
        {
            return result;
        }
        foreach ((string id, TItems items) in map)
        {
            if (workflow is null || workflow.ContainsKey(id))
            {
                result[id] = new JArray(items.ToArray());
            }
        }
        return result;
    }

    /// <summary>What the editor's workflow routes generate with: the request's generate input, and the first running ComfyUI backend's path format and features.</summary>
    public class GenerateRequest
    {
        /// <summary>The user's session.</summary>
        public Session Session;

        /// <summary>The generate-tab input, as from getGenInput.</summary>
        public JObject Input;

        /// <summary>Model folder separator the backend expects.</summary>
        public string Format;

        /// <summary>The backend's supported features.</summary>
        public HashSet<string> Features;

        /// <summary>The parameters read from <see cref="Input"/>, with their prompts parsed, or null until first needed (see <see cref="ParsedInput"/>).</summary>
        public Lazy<T2IParamInput> Parsed;

        /// <summary>
        /// A copy of the request's parameters for one workflow. They're only read once, so every workflow of a request gets the same random seed and
        /// wildcard choices, and prompt tags (also other extensions') only run once. If reading fails, every workflow gets the same error.
        /// </summary>
        public T2IParamInput ParsedInput()
        {
            Parsed ??= new(() =>
            {
                T2IParamInput input = T2IAPI.RequestToParams(Session, Input);
                input.ApplySpecialLogic();
                input.ApplyLateSpecialLogic();
                return input;
            });
            return Parsed.Value.Clone();
        }

        /// <summary>
        /// Reads the request's 'input' and picks the backend. Returns null, with the response to send in <paramref name="failure"/>, when either is missing.
        /// Without a backend that response is an error if <paramref name="errorWithoutBackend"/>, or else just "no_backend": true.
        /// </summary>
        public static GenerateRequest From(Session session, JObject rawInput, bool errorWithoutBackend, out JObject failure)
        {
            failure = null;
            if (rawInput["input"] is not JObject genInput)
            {
                failure = new JObject() { ["error"] = "Missing 'input'." };
                return null;
            }
            ComfyUIAPIAbstractBackend backend = ComfyUIBackendExtension.RunningComfyBackends.FirstOrDefault();
            if (backend is null)
            {
                failure = errorWithoutBackend ? new JObject() { ["error"] = "This needs a running local ComfyUI backend." } : new JObject() { ["no_backend"] = true };
                return null;
            }
            return new GenerateRequest()
            {
                Session = session,
                Input = genInput,
                Format = backend.SupportedFeatures.Contains("folderbackslash") ? "\\" : "/",
                Features = [.. backend.SupportedFeatures]
            };
        }

        /// <summary>Generates the workflow with the given script instead of the input's (empty for no patch). Returns the workflow, or an error message, plus the captured run (if any).</summary>
        public (JObject, string, PatchRun) Generate(string script)
        {
            List<PatchRun> captured = [];
            string oldScript = FlyPatchExtension.ScriptOverride.Value;
            List<PatchRun> oldCapture = FlyPatchExtension.Capture.Value;
            FlyPatchExtension.ScriptOverride.Value = script;
            FlyPatchExtension.Capture.Value = captured;
            try
            {
                string flow = ComfyUIAPIAbstractBackend.CreateWorkflow(ParsedInput(), w => w, Format, features: Features);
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
            foreach (InputDef listed in def.InputList.DistinctBy(i => i.Name))
            {
                InputDef input = def.Inputs[listed.Name];
                // A dynamic dropdown's sub-inputs count as optional here: which ones are needed depends on the choice (FlyPatch fills them in).
                JArray entry = [input.Name, input.Type, input.Required && listed.Parent is null ? 1 : 0];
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
