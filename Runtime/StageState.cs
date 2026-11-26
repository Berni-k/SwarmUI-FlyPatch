using System.Diagnostics;
using System.Runtime.CompilerServices;
using FlyPatch.Lang;
using Newtonsoft.Json.Linq;
using SwarmUI.Builtin_ComfyUIBackend;

namespace FlyPatch.Runtime;

/// <summary>
/// What a generation's scripts share between build stages, apart from the workflow: the model before 'on pre_sample' changed it (those changes
/// are for the main sampler only, so the model is put back after it), the main sampler's output (@sampled), and how much of their limits they used.
/// </summary>
public class StageState
{
    /// <summary>Swarm's current model when 'on pre_sample' started. Its node is Swarm's or one a script gave it, which no script can remove before 'on raw'.</summary>
    public WGNodeData ModelBeforeSampler;

    /// <summary>The model 'on pre_sample' blocks gave the main sampler, or null if they left it as it was.</summary>
    public WGNodeData SamplerModel;

    /// <summary>The current media when 'on post_sample' started: what the main sampler returned.</summary>
    public WGNodeData Sampled;

    /// <summary>How long the generation's scripts have run so far, all of them together. Only runs while one does.</summary>
    public Stopwatch ScriptTime = new();

    /// <summary>How long the generation's scripts may run, all of them together.</summary>
    public TimeSpan ScriptTimeLimit = TimeSpan.FromSeconds(10);

    /// <summary>How much text and data the generation's scripts have built, written into nodes and logged so far, as counted by <see cref="FlyValue.Size"/>.</summary>
    public long TotalSize = 0;

    /// <summary>The state of each generation, by its workflow generator.</summary>
    public static ConditionalWeakTable<WorkflowGenerator, StageState> All = new();

    /// <summary>The state of a generation, created on first use.</summary>
    public static StageState For(WorkflowGenerator g)
    {
        return All.GetValue(g, _ => new());
    }

    /// <summary>Before any script's blocks for a hook run.</summary>
    public static void BeforeHook(WorkflowGenerator g, HookKind hook)
    {
        StageState state = For(g);
        if (hook == HookKind.PreSample)
        {
            state.ModelBeforeSampler = g.CurrentModel;
            state.SamplerModel = null;
        }
        else if (hook == HookKind.PostSample)
        {
            state.Sampled = g.CurrentMedia;
            // Put the model back as it was before 'on pre_sample', unless Swarm's sampler step changed it meanwhile (then it built on it).
            if (state.SamplerModel is not null && state.ModelBeforeSampler is not null && g.CurrentModel is not null && JToken.DeepEquals(g.CurrentModel.Path, state.SamplerModel.Path))
            {
                g.CurrentModel = state.ModelBeforeSampler;
            }
            state.SamplerModel = null;
        }
    }

    /// <summary>After every script's blocks for a hook ran.</summary>
    public static void AfterHook(WorkflowGenerator g, HookKind hook)
    {
        StageState state = For(g);
        if (hook == HookKind.PreSample && state.ModelBeforeSampler is not null && g.CurrentModel is not null
            && !JToken.DeepEquals(g.CurrentModel.Path, state.ModelBeforeSampler.Path))
        {
            state.SamplerModel = g.CurrentModel;
        }
    }
}
