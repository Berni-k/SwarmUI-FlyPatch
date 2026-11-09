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
    /// <summary>The script parameter.</summary>
    public static T2IRegisteredParam<string> ScriptParam;

    /// <summary>The parameter group that holds the FlyPatch parameters.</summary>
    public static T2IParamGroup FlyPatchGroup;

    /// <summary>Per-generation interpreter state, keyed by the workflow generator running it.</summary>
    public static ConditionalWeakTable<WorkflowGenerator, PatchRun> Runs = new();

    /// <summary>Workflow step priority for the plan pass, before anything else is built.</summary>
    public const double PlanPriority = -16;

    /// <summary>When set (by the editor preview), every run started on this async flow is added to the list.</summary>
    public static AsyncLocal<List<PatchRun>> Capture = new();

    /// <summary>When set (by the editor preview), this script is used instead of the parameter value.</summary>
    public static AsyncLocal<string> ScriptOverride = new();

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

    public override void OnInit()
    {
        FlyPatchAPI.Register();
        PatchRun.ScriptLoader = name =>
        {
            string clean = FlyPatchAPI.CleanName(name);
            return clean is not null && File.Exists(FlyPatchAPI.PathFor(clean)) ? File.ReadAllText(FlyPatchAPI.PathFor(clean)) : null;
        };
        FlyPatchGroup = new("FlyPatch", Toggles: true, Open: false, IsAdvanced: true, OrderPriority: 50,
            Description: "Patch the generated ComfyUI workflow with a FlyPatch script.\nOnly applies to workflows built by Swarm's workflow generator, not to custom workflows run from the Comfy Workflow tab.");
        ScriptParam = T2IParamTypes.Register<string>(new("FlyPatch Script",
            "A FlyPatch script that modifies the generated ComfyUI workflow.\nSee the FlyPatch extension's FlyPatch_Language.md for the language.\nExample:\n  on model:\n      @model = FreeU_V2 { model: @model, b1: 1.3, b2: 1.4, s1: 0.9, s2: 0.2 }",
            "", Group: FlyPatchGroup, ViewType: ParamViewType.BIG, FeatureFlag: "comfyui", Permission: ComfyUIBackendExtension.PermDynamicCustomWorkflows, OrderPriority: 1, ChangeWeight: 0));
        WorkflowGenerator.AddStep(RunPlan, PlanPriority);
        foreach ((HookKind hook, double priority) in HookInfo.StepPriorities)
        {
            HookKind captured = hook;
            WorkflowGenerator.AddStep(g => RunHook(g, captured), priority);
        }
        WorkflowGenerator.AddModelGenStep(g => RunHook(g, HookKind.EveryModel), HookInfo.EveryModelPriority);
    }

    /// <summary>Plan step: parses the script (if any) and prepares the per-generation run state.</summary>
    public static void RunPlan(WorkflowGenerator g)
    {
        Runs.Remove(g);
        string text = ScriptOverride.Value;
        if (text is null && !g.UserInput.TryGet(ScriptParam, out text))
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(text))
        {
            // Editor previews still need a (patch-less) run, to record which nodes each hook's slots point at.
            if (Capture.Value is null)
            {
                return;
            }
            text = "";
        }
        Script script = ScriptCache.Get(text);
        PatchRun run = new(g, script);
        Runs.Add(g, run);
        Capture.Value?.Add(run);
        run.Plan();
    }

    /// <summary>Runs every scheduled block for the given hook, if this generation has a patch.</summary>
    public static void RunHook(WorkflowGenerator g, HookKind hook)
    {
        if (!Runs.TryGetValue(g, out PatchRun run))
        {
            return;
        }
        run.RunHook(hook);
        if (hook == HookKind.Raw)
        {
            run.Validate();
        }
    }
}
