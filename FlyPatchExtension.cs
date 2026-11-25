using System.IO;
using System.Runtime.CompilerServices;
using FlyPatch.Lang;
using FlyPatch.Runtime;
using SwarmUI.Accounts;
using SwarmUI.Builtin_ComfyUIBackend;
using SwarmUI.Core;
using SwarmUI.Text2Image;
using SwarmUI.Utils;

namespace FlyPatch;

/// <summary>Extension that lets users patch the generated ComfyUI workflow with a small script language.</summary>
public class FlyPatchExtension : Extension
{
    /// <summary>The script parameter: the complete script that runs.</summary>
    public static T2IRegisteredParam<string> ScriptParam;

    /// <summary>Values for the script's 'param' settings ("name=value, ..."), replacing their defaults in the script. Set by the group's controls.</summary>
    public static T2IRegisteredParam<string> SettingsParam;

    /// <summary>Name of the saved script the script came from. Only informational (eg in image metadata): the script parameter holds everything that runs.</summary>
    public static T2IRegisteredParam<string> ScriptNameParam;

    /// <summary>The texts of the saved scripts that '&lt;flypatch:name&gt;' prompt tags ran, as a JSON object of name to text. Kept in image metadata, so reusing it runs the same scripts on any server.</summary>
    public static T2IRegisteredParam<string> PromptScriptsParam;

    /// <summary>Internal (never shown or saved): the scripts this generation's prompt tags run, filled in while the prompt is parsed (see <see cref="FlyPatchPromptTags"/>).</summary>
    public static T2IRegisteredParam<string> PromptRunsParam;

    /// <summary>The parameter group that holds the FlyPatch parameters.</summary>
    public static T2IParamGroup FlyPatchGroup;

    /// <summary>Per-generation interpreter state, keyed by the workflow generator running it: one run per prompt-tag script, in prompt order, then the FlyPatch Script's.</summary>
    public static ConditionalWeakTable<WorkflowGenerator, List<PatchRun>> Runs = new();

    /// <summary>Workflow step priority for the plan pass, before anything else is built.</summary>
    public const double PlanPriority = -16;

    /// <summary>When set (by the editor preview), every run started on this async flow is added to the list.</summary>
    public static AsyncLocal<List<PatchRun>> Capture = new();

    /// <summary>When set (by the editor preview), this script is used instead of the parameter value.</summary>
    public static AsyncLocal<string> ScriptOverride = new();

    /// <inheritdoc/>
    public override void OnPreInit()
    {
        ScriptFiles.Add("Assets/flypatch_syntax.js");
        ScriptFiles.Add("Assets/flypatch_autocomplete.js");
        ScriptFiles.Add("Assets/flypatch_workflow.js");
        ScriptFiles.Add("Assets/flypatch_actions.js");
        ScriptFiles.Add("Assets/flypatch_diff.js");
        ScriptFiles.Add("Assets/flypatch_params.js");
        ScriptFiles.Add("Assets/flypatch.js");
        StyleSheetFiles.Add("Assets/flypatch.css");
    }

    /// <inheritdoc/>
    public override void OnInit()
    {
        FlyPatchAPI.ExtensionDir = Path.GetFullPath(FilePath);
        FlyPatchAPI.Register();
        TrustedNodePacks.Register();
        FlyPatchGroup = new("FlyPatch", Toggles: true, Open: false, IsAdvanced: true, OrderPriority: 50,
            Description: "Patch the generated ComfyUI workflow with a FlyPatch script.\nOnly applies to workflows built by Swarm's workflow generator, not to custom workflows run from the Comfy Workflow tab.");
        // DoNotSave on the four parameters the browser holds: Swarm remembers parameters over page reloads in one cookie each, which can't hold
        // a script over about 4 KB and then silently keeps an older value. The FlyPatch group remembers them itself, together, in the browser's
        // local storage (flypatch.js). Metadata, presets and reuse don't use this flag.
        // The first words of the FlyPatch Script and FlyPatch Prompt Scripts descriptions are how flypatch.css finds their values in an image's info.
        ScriptParam = T2IParamTypes.Register<string>(new("FlyPatch Script",
            "The FlyPatch script that modifies the generated ComfyUI workflow (the whole text, so it works on any server).\nSeveral scripts run one after the other: they're separated by a line holding only an ASCII record separator (U+001E), and FlyPatch Script Name and FlyPatch Settings hold one entry per script the same way. The FlyPatch group writes these.\nSee the FlyPatch extension's docs/FlyPatch_Language.md for the language.",
            "", Group: FlyPatchGroup, ViewType: ParamViewType.BIG, FeatureFlag: "comfyui", Permission: ComfyUIBackendExtension.PermDynamicCustomWorkflows, OrderPriority: 1, ChangeWeight: 0, DoNotSave: true));
        SettingsParam = T2IParamTypes.Register<string>(new("FlyPatch Settings",
            "Values for the FlyPatch Script's settings (its 'param' lines), as 'name=value' separated by commas, eg 'upscale=1.5, method=lanczos' (quote a value that has commas). Settings left out keep the script's defaults.\nThe setting controls in the FlyPatch group fill this in. In a preset, '{value}' keeps the current settings, so a preset can change just some of them.",
            "", Group: FlyPatchGroup, FeatureFlag: "comfyui", Permission: ComfyUIBackendExtension.PermDynamicCustomWorkflows, OrderPriority: 1.5, ChangeWeight: 0, DoNotSave: true));
        ScriptNameParam = T2IParamTypes.Register<string>(new("FlyPatch Script Name",
            "Name of the saved FlyPatch script the FlyPatch Script came from. Only informational while FlyPatch Script has the text, which is what runs.\nWith FlyPatch Script empty (eg a preset that only holds the name), the saved script of this name runs.",
            "", Group: FlyPatchGroup, FeatureFlag: "comfyui", Permission: ComfyUIBackendExtension.PermDynamicCustomWorkflows, OrderPriority: 2, ChangeWeight: 0, IntentionalUnused: true, DoNotSave: true));
        PromptScriptsParam = T2IParamTypes.Register<string>(new("FlyPatch Prompt Scripts",
            "The saved FlyPatch scripts that '<flypatch:name>' prompt tags ran, with their whole text, so reusing an image's parameters runs the same scripts on any server.\nFilled in automatically. Tags use these texts before the saved scripts; clear it to use the saved scripts instead.",
            "", Group: FlyPatchGroup, FeatureFlag: "comfyui", Permission: ComfyUIBackendExtension.PermDynamicCustomWorkflows, OrderPriority: 3, ChangeWeight: 0, IntentionalUnused: true, DoNotSave: true));
        PromptRunsParam = T2IParamTypes.Register<string>(new("FlyPatch Prompt Runs",
            "Internal: the scripts this generation's '<flypatch:name>' prompt tags run. Filled in while the prompt is parsed.",
            "", Group: FlyPatchGroup, FeatureFlag: "comfyui", Permission: ComfyUIBackendExtension.PermDynamicCustomWorkflows, OrderPriority: 4, ChangeWeight: 0, IntentionalUnused: true,
            VisibleNormally: false, HideFromMetadata: true));
        FlyPatchPromptTags.Register();
        WorkflowGenerator.AddStep(RunPlan, PlanPriority);
        foreach ((HookKind hook, double priority) in HookInfo.StepPriorities)
        {
            HookKind captured = hook;
            WorkflowGenerator.AddStep(g => RunHook(g, captured), priority);
        }
        WorkflowGenerator.AddModelGenStep(g => RunHook(g, HookKind.EveryModel), HookInfo.EveryModelPriority);
    }

    /// <summary>
    /// Plan step: parses the scripts and prepares the per-generation run state. Scripts from '&lt;flypatch:name&gt;' prompt tags run first, in prompt order,
    /// each on its own (own names, settings and line numbers); then the FlyPatch group's scripts in order (or the editor's text, in previews), each
    /// building on what the ones before it did.
    /// </summary>
    public static void RunPlan(WorkflowGenerator g)
    {
        Runs.Remove(g);
        List<PatchRun> runs = [];
        foreach (FlyPatchPromptTags.TagRun tagRun in FlyPatchPromptTags.RunsFor(g.UserInput))
        {
            string label = $"'{tagRun.Name}' (from the prompt)";
            runs.Add(new PatchRun(g, ScriptCache.Get(tagRun.Text, label)) { Label = label, Settings = tagRun.Settings });
        }
        if (ScriptOverride.Value is string previewText)
        {
            // The editor's preview: its text, with the settings it sends (the edited script's own). Previews always get a run (even an empty
            // script), to record which nodes each hook's slots point at.
            if (!string.IsNullOrWhiteSpace(previewText) || Capture.Value is not null)
            {
                PatchRun run = new(g, ScriptCache.Get(previewText));
                if (g.UserInput is not null && g.UserInput.TryGet(SettingsParam, out string settingsText))
                {
                    run.Settings = FlyPatchPromptTags.ParseSettings(ScriptList.Split(settingsText).FirstOrDefault(), out run.BadSettings);
                }
                runs.Add(run);
                Capture.Value?.Add(run);
            }
        }
        else if (g.UserInput is not null)
        {
            runs.AddRange(GroupRuns(g));
        }
        if (runs.Count == 0)
        {
            return;
        }
        Runs.Add(g, runs);
        foreach (PatchRun run in runs)
        {
            run.Plan();
        }
    }

    /// <summary>One of the FlyPatch group's scripts: the same entry of the FlyPatch Script, Script Name and Settings parameters (see <see cref="ScriptList"/>).</summary>
    public record GroupScript(string Name, string Text, string Settings);

    /// <summary>
    /// The FlyPatch group's scripts from the three parameters' values, entry by entry (an entry a parameter lacks counts as empty), one per row
    /// of the group. A row set to 'None' is an empty entry, which runs nothing but keeps its place, so later scripts keep their numbers.
    /// </summary>
    public static List<GroupScript> GroupScripts(string scripts, string names, string settings)
    {
        List<string> texts = ScriptList.Split(scripts ?? ""), nameList = ScriptList.Split(names ?? ""), settingList = ScriptList.Split(settings ?? "");
        int count = Math.Max(texts.Count, Math.Max(nameList.Count, settingList.Count));
        List<GroupScript> result = [];
        for (int i = 0; i < count; i++)
        {
            result.Add(new(i < nameList.Count ? nameList[i].Trim() : "", i < texts.Count ? texts[i] : "", i < settingList.Count ? settingList[i] : ""));
        }
        return result;
    }

    /// <summary>
    /// The runs for the FlyPatch group's scripts, in order. A script named without its text (eg a preset that only holds the name) gets the saved
    /// script's text, which then goes into FlyPatch Script, so the image's metadata carries it like any other.
    /// </summary>
    public static List<PatchRun> GroupRuns(WorkflowGenerator g)
    {
        T2IParamInput input = g.UserInput;
        input.TryGet(ScriptParam, out string scripts);
        input.TryGet(ScriptNameParam, out string names);
        input.TryGet(SettingsParam, out string settings);
        List<GroupScript> group = GroupScripts(scripts, names, settings);
        List<PatchRun> runs = [];
        bool filledIn = false;
        for (int i = 0; i < group.Count; i++)
        {
            GroupScript script = group[i];
            if (string.IsNullOrWhiteSpace(script.Text) && script.Name.Length > 0 && SavedScriptText(input, script.Name) is string saved)
            {
                script = script with { Text = saved };
                group[i] = script;
                filledIn = true;
            }
            if (string.IsNullOrWhiteSpace(script.Text))
            {
                continue;
            }
            // With several rows, errors say which script, numbered like the group's rows (with one, they read as before).
            string label = group.Count < 2 ? null : script.Name.Length > 0 ? $"'{script.Name}' (script {i + 1})" : $"script {i + 1}";
            PatchRun run = new(g, ScriptCache.Get(script.Text, label)) { Label = label };
            run.Settings = FlyPatchPromptTags.ParseSettings(script.Settings, out run.BadSettings);
            runs.Add(run);
            Capture.Value?.Add(run);
        }
        if (filledIn)
        {
            input.Set(ScriptParam, ScriptList.Join(group.Select(s => s.Text)));
            input.Set(ScriptNameParam, ScriptList.Join(group.Select(s => s.Name)));
            input.Set(SettingsParam, ScriptList.Join(group.Select(s => s.Settings)));
        }
        return runs;
    }

    /// <summary>The text of the saved script of the given name, for a script the parameters name without its text, or null.</summary>
    public static string SavedScriptText(T2IParamInput input, string written)
    {
        if (FlyPatchAPI.CleanName(written) is not string name)
        {
            return null;
        }
        Session session = input.SourceSession;
        if (session is null || !session.User.HasPermission(FlyPatchAPI.ScriptPermission))
        {
            return null;
        }
        string path = FlyPatchAPI.FindScript(session, name);
        if (path is null)
        {
            Logs.Warning($"FlyPatch: the script '{name}' named by FlyPatch Script Name isn't saved on this server, so it didn't run.");
            return null;
        }
        return File.ReadAllText(path);
    }

    /// <summary>Runs every scheduled block for the given hook, if this generation has patches.</summary>
    public static void RunHook(WorkflowGenerator g, HookKind hook)
    {
        if (!Runs.TryGetValue(g, out List<PatchRun> runs))
        {
            return;
        }
        StageState.BeforeHook(g, hook);
        foreach (PatchRun run in runs)
        {
            run.RunHook(hook);
            if (hook == HookKind.Raw)
            {
                run.Validate();
            }
        }
        StageState.AfterHook(g, hook);
    }
}
