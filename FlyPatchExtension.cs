using System.IO;
using System.Runtime.CompilerServices;
using FlyPatch.Lang;
using FlyPatch.Runtime;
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
        FlyPatchAPI.ExamplesDir = Path.GetFullPath(Path.Combine(FilePath, "examples"));
        FlyPatchAPI.Register();
        FlyPatchGroup = new("FlyPatch", Toggles: true, Open: false, IsAdvanced: true, OrderPriority: 50,
            Description: "Patch the generated ComfyUI workflow with a FlyPatch script.\nOnly applies to workflows built by Swarm's workflow generator, not to custom workflows run from the Comfy Workflow tab.");
        ScriptParam = T2IParamTypes.Register<string>(new("FlyPatch Script",
            "The FlyPatch script that modifies the generated ComfyUI workflow (the whole text, so it works on any server).\nSee the FlyPatch extension's docs/FlyPatch_Language.md for the language.",
            "", Group: FlyPatchGroup, ViewType: ParamViewType.BIG, FeatureFlag: "comfyui", Permission: ComfyUIBackendExtension.PermDynamicCustomWorkflows, OrderPriority: 1, ChangeWeight: 0));
        ScriptNameParam = T2IParamTypes.Register<string>(new("FlyPatch Script Name",
            "Name of the saved FlyPatch script the FlyPatch Script came from. Only informational: the FlyPatch Script holds everything that runs.",
            "", Group: FlyPatchGroup, FeatureFlag: "comfyui", Permission: ComfyUIBackendExtension.PermDynamicCustomWorkflows, OrderPriority: 2, ChangeWeight: 0, IntentionalUnused: true));
        PromptScriptsParam = T2IParamTypes.Register<string>(new("FlyPatch Prompt Scripts",
            "The saved FlyPatch scripts that '<flypatch:name>' prompt tags ran, with their whole text, so reusing an image's parameters runs the same scripts on any server.\nFilled in automatically. Tags use these texts before the saved scripts; clear it to use the saved scripts instead.",
            "", Group: FlyPatchGroup, FeatureFlag: "comfyui", Permission: ComfyUIBackendExtension.PermDynamicCustomWorkflows, OrderPriority: 3, ChangeWeight: 0, IntentionalUnused: true));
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
    /// each on its own (own names, settings and line numbers); then the FlyPatch Script (or the editor's text, in previews), which builds on them.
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
        string text = ScriptOverride.Value;
        if (text is null && g.UserInput is not null)
        {
            g.UserInput.TryGet(ScriptParam, out text);
        }
        // Editor previews always get a run for the script (even an empty one), to record which nodes each hook's slots point at.
        if (!string.IsNullOrWhiteSpace(text) || Capture.Value is not null)
        {
            PatchRun run = new(g, ScriptCache.Get(text ?? ""));
            runs.Add(run);
            Capture.Value?.Add(run);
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

    /// <summary>Runs every scheduled block for the given hook, if this generation has patches.</summary>
    public static void RunHook(WorkflowGenerator g, HookKind hook)
    {
        if (!Runs.TryGetValue(g, out List<PatchRun> runs))
        {
            return;
        }
        foreach (PatchRun run in runs)
        {
            run.RunHook(hook);
            if (hook == HookKind.Raw)
            {
                run.Validate();
            }
        }
    }
}
