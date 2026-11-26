using System.Globalization;
using FlyPatch.Lang;
using Newtonsoft.Json.Linq;
using SwarmUI.Builtin_ComfyUIBackend;
using SwarmUI.Text2Image;
using SwarmUI.Utils;

namespace FlyPatch.Runtime;

/// <summary>Hook timing information.</summary>
public static class HookInfo
{
    /// <summary>Workflow generator step priority for each hook that runs as a normal step. Recheck against Swarm's WorkflowGeneratorSteps.cs if its priorities change. The plan pass runs at -16 (FlyPatchExtension.PlanPriority).</summary>
    public static readonly List<(HookKind, double)> StepPriorities =
    [
        (HookKind.Model, -14.5),      // after model load (-15)
        (HookKind.PreSample, -5.5),   // before the sampler (-5)
        (HookKind.PostSample, -4.9),  // before the refiner (-4)
        (HookKind.PreDecode, 0.5),    // before decode (1)
        (HookKind.Image, 1.5),        // before segment processing (5)
        (HookKind.FinalImage, 99),    // before the final save (100)
        (HookKind.Raw, 10000)         // after post-cleanup (200): the finished workflow
    ];

    /// <summary>Model-gen step priority for 'on every_model' (after Swarm's own model-gen steps, which end at -3).</summary>
    public const double EveryModelPriority = -2.5;

    /// <summary>Gets the script name of a hook.</summary>
    public static string Name(HookKind hook)
    {
        foreach ((string name, HookKind kind) in Parser.HookNames)
        {
            if (kind == hook)
            {
                return name;
            }
        }
        return $"{hook}";
    }
}

/// <summary>Variable scope.</summary>
public class Env(Env parent, bool barrier)
{
    /// <summary>Enclosing scope, or null for the global scope.</summary>
    public Env Parent = parent;

    /// <summary>If true, new names assigned in nested scopes are defined here.</summary>
    public bool Barrier = barrier;

    /// <summary>Variables defined directly in this scope.</summary>
    public Dictionary<string, FlyValue> Vars = [];

    /// <summary>Looks up a variable in this scope or any parent.</summary>
    public bool TryGet(string name, out FlyValue value)
    {
        for (Env env = this; env is not null; env = env.Parent)
        {
            if (env.Vars.TryGetValue(name, out value))
            {
                return true;
            }
        }
        value = null;
        return false;
    }

    /// <summary>Assigns a variable: rebinds an existing one, or defines it in the nearest barrier scope.</summary>
    public void Assign(string name, FlyValue value)
    {
        Env barrierScope = null;
        for (Env env = this; env is not null; env = env.Parent)
        {
            if (env.Vars.ContainsKey(name))
            {
                env.Vars[name] = value;
                return;
            }
            if (env.Barrier && barrierScope is null)
            {
                barrierScope = env;
            }
        }
        (barrierScope ?? this).Vars[name] = value;
    }

    /// <summary>All variable names visible from this scope.</summary>
    public IEnumerable<string> AllNames()
    {
        for (Env env = this; env is not null; env = env.Parent)
        {
            foreach (string name in env.Vars.Keys)
            {
                yield return name;
            }
        }
    }
}

/// <summary>A block of statements scheduled to run in a hook.</summary>
public class ScheduledBlock
{
    /// <summary>The hook it runs in.</summary>
    public HookKind Hook;

    /// <summary>Source order, to keep blocks of the same hook in order.</summary>
    public int Sequence;

    /// <summary>The statements.</summary>
    public List<Stmt> Body;

    /// <summary>True if written as an 'on' block (false for top-level statements deferred to 'on raw').</summary>
    public bool FromOn;
}

/// <summary>Thrown internally when the plan pass meets something that needs the workflow; the statement is then deferred to 'on raw'.</summary>
public class DeferToHookException : Exception
{
    /// <summary>Shared instance.</summary>
    public static readonly DeferToHookException Instance = new();
}

/// <summary>Per-generation FlyPatch interpreter state.</summary>
public partial class PatchRun(WorkflowGenerator g, Script script)
{
    /// <summary>The workflow generator being patched.</summary>
    public WorkflowGenerator G = g;

    /// <summary>The script.</summary>
    public Script Script = script;

    /// <summary>Which script this is, for messages (eg "'sharpen' (from the prompt)"), or null for the FlyPatch Script parameter.</summary>
    public string Label;

    /// <summary>Values for the script's 'param' settings that replace their defaults (from a prompt tag's brackets, or the FlyPatch Settings parameter), by name, or null.</summary>
    public Dictionary<string, string> Settings;

    /// <summary>Setting entries that couldn't be read (no 'name='), warned about when planning.</summary>
    public List<string> BadSettings = [];

    /// <summary>Comfy node info.</summary>
    public ObjectInfo Info = ObjectInfo.Current();

    /// <summary>Global variable scope.</summary>
    public Env Globals = new(null, true);

    /// <summary>Scheduled blocks, sorted by hook then source order after planning.</summary>
    public List<ScheduledBlock> Schedule = [];

    /// <summary>IDs of nodes created by this patch.</summary>
    public HashSet<string> Created = [];

    /// <summary>
    /// Nodes this patch made itself: with 'new', and a branch's copies. Swarm never remembers these for reuse, so unlike its own nodes (and the
    /// nodes it makes for the patch, eg a decode for reading '@image' or a 'save'), they can be removed or bypassed while Swarm is still building,
    /// until they're <see cref="HandedOver"/>.
    /// </summary>
    public HashSet<string> OwnNodes = [];

    /// <summary>
    /// The patch's own nodes it gave Swarm through a slot (eg '@model = new ...'). From then on Swarm, and other extensions, may keep links to
    /// them for their later steps, where FlyPatch can't see or move them, so they're treated like Swarm's nodes: removed or bypassed only in 'on raw'.
    /// </summary>
    public HashSet<string> HandedOver = [];

    /// <summary>Swarm's (not patch-created) nodes when the current hook started, in node order, with their classes. Selector indexes count these (see <see cref="IndexPool"/>).</summary>
    public List<(string Id, string Class)> IndexBase;

    /// <summary>Creation order of patch-created nodes.</summary>
    public Dictionary<string, int> CreatedOrder = [];

    /// <summary>Nodes created or modified by this patch, mapped to the source line that last touched them.</summary>
    public Dictionary<string, int> Touched = [];

    /// <summary>Inputs this patch removed (set to null) from existing nodes, as "id/name". A required one the workflow never had is left out as it was; one the patch removed is an error.</summary>
    public HashSet<string> RemovedInputs = [];

    /// <summary>Nodes removed by this patch, mapped to the source line that removed them.</summary>
    public Dictionary<string, int> Removed = [];

    /// <summary>True during the plan pass.</summary>
    public bool Planning = false;

    /// <summary>The hook currently running, or null.</summary>
    public HookKind? CurrentHook = null;

    /// <summary>Source line of the statement currently running.</summary>
    public int CurrentLine = 0;

    /// <summary>Warnings already logged, to avoid spam from loops.</summary>
    public HashSet<string> WarnedOnce = [];

    /// <summary>
    /// True for editor previews. Only previews keep the editor-only data (per-line nodes, names, spans, hook markers, changed inputs, removed-node copies, messages),
    /// and since they run on every edit and show their messages in the editor, they only write to the server log at debug level.
    /// </summary>
    public bool IsPreview = FlyPatchExtension.Capture.Value is not null;

    /// <summary>Writes a message to the server log: Info for real generations, Debug for editor previews.</summary>
    public void LogInfo(string text)
    {
        if (IsPreview)
        {
            Logs.Debug(text);
        }
        else
        {
            Logs.Info(text);
        }
    }

    /// <summary>Inputs whose value was changed by the patch on pre-existing nodes, by node ID (for the editor's diff view).</summary>
    public Dictionary<string, HashSet<string>> ChangedInputs = [];

    /// <summary>Inputs on pre-existing nodes where the patch only changed connections (eg a splice or reroute moved the link), by node ID (for the editor's diff view). An input is never in both maps.</summary>
    public Dictionary<string, HashSet<string>> RewiredInputs = [];

    /// <summary>Copies of nodes removed by the patch, by node ID (for the editor's diff view).</summary>
    public Dictionary<string, JObject> RemovedNodes = [];

    /// <summary>Messages from 'log', 'dump' and warnings, in order (for the editor's output panel).</summary>
    public List<JObject> Messages = [];

    /// <summary>Nodes created, changed or removed by each source line (for the editor's cursor-line highlight).</summary>
    public Dictionary<int, HashSet<string>> LineAffected = [];

    /// <summary>Nodes each source line looked up or read from, without changing them (for the editor's cursor-line highlight).</summary>
    public Dictionary<int, HashSet<string>> LineReferenced = [];

    /// <summary>Records a node against the current source line in one of the per-line maps.</summary>
    public void NoteLine(Dictionary<int, HashSet<string>> map, string id)
    {
        if (IsPreview && CurrentLine > 0 && id is not null)
        {
            AddToSet(map, CurrentLine, id);
        }
    }

    /// <summary>Records that the current line read from the node(s) a value refers to.</summary>
    public void NoteReference(FlyValue value)
    {
        if (!IsPreview || value is null)
        {
            return;
        }
        if (value.Kind == ValueKind.Node || value.Kind == ValueKind.Output)
        {
            NoteLine(LineReferenced, value.NodeId);
        }
        else if (value.Kind == ValueKind.NodeSet)
        {
            foreach (string id in value.NodeIds)
            {
                NoteLine(LineReferenced, id);
            }
        }
    }

    /// <summary>The blocks the running statement is nested in, outermost first (eg "on model", "for dec"), for the editor's node name labels.</summary>
    public List<string> ContextStack = [];

    /// <summary>Every name a node was given during the run, with its block context (eg "on model: for dec: tiled ="), by node ID, in the order given.</summary>
    public Dictionary<string, List<string>> NodeLabels = [];

    /// <summary>Runs an action inside a named block context (or as-is for a null context).</summary>
    public void WithContext(string context, Action action)
    {
        if (context is null || !IsPreview)
        {
            action();
            return;
        }
        ContextStack.Add(context);
        try
        {
            action();
        }
        finally
        {
            ContextStack.RemoveAt(ContextStack.Count - 1);
        }
    }

    /// <summary>Records that a node (or one of its outputs) was given a name, prefixed by the blocks it happened in.</summary>
    public void RecordName(string label, FlyValue value)
    {
        if (!IsPreview)
        {
            return;
        }
        string id = value is null ? null : value.Kind switch
        {
            ValueKind.Node or ValueKind.Output => value.NodeId,
            ValueKind.NodeSet when value.NodeIds.Count == 1 => value.NodeIds[0],
            _ => null
        };
        if (id is null)
        {
            return;
        }
        string full = string.Concat(ContextStack.Select(c => $"{c}: ")) + label;
        if (!NodeLabels.TryGetValue(id, out List<string> labels))
        {
            labels = [];
            NodeLabels[id] = labels;
        }
        if (!labels.Contains(full))
        {
            labels.Add(full);
        }
    }

    /// <summary>For the editor: which node each hook's writable slots point at when the hook starts, by node ID ({hook, slot, output, load?}).</summary>
    public Dictionary<string, List<JObject>> HookMarkers = [];

    /// <summary>
    /// Records where the hook's writable slots point, straight from Swarm's trackers (no conversion nodes are created).
    /// The editor offers these as 'on hook' snippets on the node a hook block would build on.
    /// When several hooks point the same slot at the same output, only the earliest is kept (patching there does practically the same),
    /// except that 'on model' replaces the base model's 'every_model' marker.
    /// </summary>
    public void RecordHookSlots(HookKind hook)
    {
        string hookName = HookInfo.Name(hook);
        string loadType = hook == HookKind.EveryModel ? G.LoadingModelType : null;
        void add(string slot, JArray path)
        {
            if (path is null || path.Count != 2 || !G.Workflow.ContainsKey($"{path[0]}"))
            {
                return;
            }
            string id = $"{path[0]}";
            if (!HookMarkers.TryGetValue(id, out List<JObject> list))
            {
                list = [];
                HookMarkers[id] = list;
            }
            string output = $"{path[1]}";
            string everyModel = HookInfo.Name(HookKind.EveryModel);
            bool sameSpot(JObject m) => $"{m["slot"]}" == slot && $"{m["output"]}" == output;
            if (hook == HookKind.EveryModel)
            {
                // Each load gets its own every_model snippet, unless an earlier hook already covers this output.
                if (list.Any(m => sameSpot(m) && ($"{m["hook"]}" != everyModel || $"{m["load"]}" == loadType)))
                {
                    return;
                }
            }
            else
            {
                // Hooks run in order, so an existing marker for the same slot and output is from an earlier hook: keep only that one.
                if (list.Any(m => sameSpot(m) && $"{m["hook"]}" != everyModel))
                {
                    return;
                }
                // The base model's every_model load runs before 'on model'; for the same output, 'on model' is the simpler place to patch.
                if (hook == HookKind.Model)
                {
                    list.RemoveAll(m => sameSpot(m) && $"{m["hook"]}" == everyModel);
                }
            }
            JObject marker = new() { ["hook"] = hookName, ["slot"] = slot, ["output"] = path[1] };
            if (loadType is not null)
            {
                marker["load"] = loadType;
            }
            list.Add(marker);
        }
        switch (hook)
        {
            case HookKind.Model:
                add("model", G.CurrentModel?.Path);
                add("clip", G.CurrentTextEnc?.Path);
                add("vae", G.CurrentVae?.Path);
                break;
            case HookKind.EveryModel:
                add("model", G.LoadingModel);
                add("clip", G.LoadingClip);
                add("vae", G.LoadingVAE);
                break;
            case HookKind.PreSample:
                add("model", G.CurrentModel?.Path);
                add("positive", G.FinalPrompt);
                add("negative", G.FinalNegativePrompt);
                add("latent", G.CurrentMedia?.Path);
                break;
            case HookKind.PostSample:
                add("latent", G.CurrentMedia?.Path);
                break;
            case HookKind.PreDecode:
                add("latent", G.CurrentMedia?.Path);
                add("vae", G.CurrentVae?.Path);
                break;
            case HookKind.Image:
            case HookKind.FinalImage:
                add("image", G.CurrentMedia?.Path);
                break;
        }
    }

    /// <summary>Records a message for the editor.</summary>
    public void AddMessage(string kind, string text)
    {
        if (IsPreview && Messages.Count < 500)
        {
            Messages.Add(new JObject() { ["kind"] = kind, ["line"] = CurrentLine, ["text"] = text });
        }
    }

    /// <summary>Records that an input of a node was changed on the current line. <paramref name="rewire"/> means only a connection changed (link to link, or a link added or removed), which the editor shows as "rewired"; any value change wins over that.</summary>
    public void MarkChanged(string id, string input, bool rewire)
    {
        Touch(id);
        if (!IsPreview || Created.Contains(id))
        {
            return;
        }
        if (rewire)
        {
            if (ChangedInputs.TryGetValue(id, out HashSet<string> changed) && changed.Contains(input))
            {
                return;
            }
            AddToSet(RewiredInputs, id, input);
        }
        else
        {
            AddToSet(ChangedInputs, id, input);
            if (RewiredInputs.TryGetValue(id, out HashSet<string> rewired) && rewired.Remove(input) && rewired.Count == 0)
            {
                RewiredInputs.Remove(id);
            }
        }
    }

    /// <summary>Adds a value to the set stored under a key, creating the set if needed.</summary>
    public static void AddToSet<TKey>(Dictionary<TKey, HashSet<string>> map, TKey key, string value)
    {
        if (!map.TryGetValue(key, out HashSet<string> set))
        {
            set = [];
            map[key] = set;
        }
        set.Add(value);
    }

    /// <summary>Logs a warning for the current line.</summary>
    public void Warn(string message)
    {
        string full = $"FlyPatch{(Label is null ? "" : $" {Label}")} line {CurrentLine}: {message}";
        if (WarnedOnce.Add(full))
        {
            if (IsPreview)
            {
                Logs.Debug(full);
            }
            else
            {
                Logs.Warning(full);
            }
            AddMessage("warning", message);
        }
    }

    /// <summary>Source line of the error that stopped this run, or 0.</summary>
    public int ErrorLine = 0;

    /// <summary>Converts any exception from running the script into a user-facing Swarm error.</summary>
    public Exception WrapError(Exception ex)
    {
        ErrorLine = ex is FlyPatchException lineEx && lineEx.Line > 0 ? lineEx.Line : CurrentLine;
        if (ex is FlyPatchException fpe)
        {
            if (fpe.Line <= 0)
            {
                fpe.Line = CurrentLine;
            }
            return new SwarmUserErrorException(fpe.Format(Script.SourceLines, Label));
        }
        if (ex is SwarmReadableErrorException)
        {
            return new SwarmUserErrorException(new FlyPatchException(ex.Message, CurrentLine, 0).Format(Script.SourceLines, Label));
        }
        Logs.Error($"FlyPatch internal error at line {CurrentLine}: {ex.ReadableString()}");
        return new SwarmUserErrorException(new FlyPatchException($"internal error: {ex.Message}", CurrentLine, 0).Format(Script.SourceLines, Label));
    }

    #region Limits

    // Far above what any real script needs: they only keep a pathological one from running forever or using up the server's memory.

    /// <summary>Most nodes a script may create.</summary>
    public const int MaxCreatedNodes = 2000;

    /// <summary>The biggest text, list or object a script may build (see <see cref="FlyValue.Size"/>). Existing values, eg an embedded image, can be bigger.</summary>
    public const long MaxBuiltSize = 10_000_000;

    /// <summary>Most text and data a generation's scripts may build, write into nodes and log, all together.</summary>
    public const long MaxTotalSize = 100_000_000;

    /// <summary>What the generation's scripts share, such as how much of the limits they used.</summary>
    public StageState Stage = StageState.For(g);

    /// <summary>Stops the script when the generation's scripts used up their time, or the user interrupted the generation. Called all along while it runs.</summary>
    public void CheckTime()
    {
        if (Stage.ScriptTime.Elapsed > Stage.ScriptTimeLimit)
        {
            throw new FlyPatchException($"the scripts took longer than {Stage.ScriptTimeLimit.TotalSeconds.ToString(CultureInfo.InvariantCulture)} seconds; look for loops or filters inside each other");
        }
        if (!IsPreview && G.UserInput is not null && G.UserInput.InterruptToken.IsCancellationRequested)
        {
            // Swarm ends an interrupted generation quietly on this one.
            throw new TaskCanceledException();
        }
    }

    /// <summary>Checks that the script may create another node.</summary>
    /// <param name="pending">Nodes created that aren't in <see cref="Created"/> yet.</param>
    public void CheckNodeCount(int pending = 0)
    {
        if (Created.Count + pending >= MaxCreatedNodes)
        {
            throw new FlyPatchException($"the script creates too many nodes (more than {MaxCreatedNodes})");
        }
    }

    /// <summary>Counts text or data of the given size (see <see cref="FlyValue.Size"/>) towards what the generation's scripts may use.</summary>
    public void CountSize(long size)
    {
        Stage.TotalSize += size;
        if (Stage.TotalSize > MaxTotalSize)
        {
            throw new FlyPatchException($"the scripts build, write or log too much text or data (more than {MaxTotalSize / 1_000_000} million characters)");
        }
    }

    /// <summary>Checks (and counts) a text, list or object of the given size that the script is about to build.</summary>
    public void CountBuilt(long size)
    {
        if (size > MaxBuiltSize)
        {
            throw new FlyPatchException($"a text, list or object this big can't be built (more than {MaxBuiltSize / 1_000_000} million characters)");
        }
        CountSize(size);
    }

    #endregion

    #region Planning

    /// <summary>Runs the plan pass: evaluates top-level conditions and constants, and schedules everything else into hooks.</summary>
    public void Plan()
    {
        Planning = true;
        Stage.ScriptTime.Start();
        try
        {
            // 'require model_class' first: running a script on the wrong model is the error to report, not whatever else breaks there.
            foreach (RequireStmt modelClass in Script.Statements.OfType<RequireStmt>().Where(r => r.ModelClasses is not null))
            {
                CurrentLine = modelClass.Line;
                ExecRequire(modelClass, Globals);
            }
            foreach (Stmt stmt in Script.Statements)
            {
                PlanStmt(stmt);
            }
        }
        catch (Exception ex) when (ex is not SwarmUserErrorException and not TaskCanceledException)
        {
            throw WrapError(ex);
        }
        finally
        {
            Stage.ScriptTime.Stop();
            Planning = false;
        }
        CurrentLine = 0;
        foreach (string bad in BadSettings)
        {
            Warn($"the setting '{bad}' was ignored (write settings as 'name=value', separated by commas)");
        }
        if (Settings is not null)
        {
            foreach (string name in Settings.Keys.Where(n => !UsedSettings.Contains(n)))
            {
                Warn($"setting '{name}' was given, but the script has no 'param {name}'");
            }
        }
        Schedule = [.. Schedule.OrderBy(b => (int)b.Hook).ThenBy(b => b.Sequence)];
    }

    /// <summary>Names of the <see cref="Settings"/> that matched a 'param' of the script.</summary>
    public HashSet<string> UsedSettings = [];

    /// <summary>The value of a 'param': its setting from <see cref="Settings"/> if given (checked against the param's type, range and choices), otherwise its default.</summary>
    public FlyValue ParamValue(ParamStmt param)
    {
        if (Settings is null || !Settings.TryGetValue(param.Name, out string raw))
        {
            return param.Default;
        }
        UsedSettings.Add(param.Name);
        // Already trimmed, with any quotes taken off, by FlyPatchPromptTags.ParseSettings (so a quoted value keeps its spaces).
        FlyValue value;
        if (param.Default.IsNumber)
        {
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double number))
            {
                throw new FlyPatchException($"setting '{param.Name}' needs a number, not '{raw}'");
            }
            value = param.Default.Kind == ValueKind.Int && number == Math.Floor(number) && Math.Abs(number) < long.MaxValue ? FlyValue.FromInt((long)number) : FlyValue.FromFloat(number);
            if (param.Min is not null && param.Max is not null && (number < param.Min.AsDouble || number > param.Max.AsDouble))
            {
                throw new FlyPatchException($"setting '{param.Name}' must be between {param.Min.ToDisplay()} and {param.Max.ToDisplay()}, not {raw}");
            }
        }
        else if (param.Default.Kind == ValueKind.Bool)
        {
            if (!bool.TryParse(raw, out bool flag))
            {
                throw new FlyPatchException($"setting '{param.Name}' needs true or false, not '{raw}'");
            }
            value = FlyValue.FromBool(flag);
        }
        else
        {
            value = FlyValue.FromString(raw);
        }
        if (param.Choices is not null && !param.Choices.Any(c => ValuesEqual(c, value)))
        {
            throw new FlyPatchException($"setting '{param.Name}' must be one of {string.Join(", ", param.Choices.Select(c => c.ToDisplay()))}, not '{raw}'");
        }
        return value;
    }

    /// <summary>Adds statements to the schedule.</summary>
    public void ScheduleBlock(HookKind hook, List<Stmt> body, bool fromOn = false)
    {
        Schedule.Add(new ScheduledBlock() { Hook = hook, Sequence = Schedule.Count, Body = body, FromOn = fromOn });
    }

    /// <summary>Plans one top-level statement.</summary>
    public void PlanStmt(Stmt stmt)
    {
        CurrentLine = stmt.Line;
        switch (stmt)
        {
            case OnStmt on:
                ScheduleBlock(on.Hook, on.Body, true);
                return;
            case IfStmt ifStmt:
                foreach (IfBranch branch in ifStmt.Branches)
                {
                    CurrentLine = branch.Condition.Line > 0 ? branch.Condition.Line : stmt.Line;
                    FlyValue cond;
                    try
                    {
                        cond = Eval(branch.Condition, Globals);
                    }
                    catch (DeferToHookException)
                    {
                        throw new FlyPatchException("a top-level 'if' is decided before the workflow is built, so its condition can't look at nodes or slots; move this 'if' inside an 'on' block");
                    }
                    if (cond.IsTruthy())
                    {
                        foreach (Stmt inner in branch.Body)
                        {
                            PlanStmt(inner);
                        }
                        return;
                    }
                }
                if (ifStmt.Else is not null)
                {
                    foreach (Stmt inner in ifStmt.Else)
                    {
                        PlanStmt(inner);
                    }
                }
                return;
            case ParamStmt param:
                // The default written in the script (the editor's settings controls rewrite it), or a prompt tag's setting.
                CurrentLine = param.Line;
                Globals.Vars[param.Name] = ParamValue(param);
                return;
            case RequireStmt { ModelClasses: not null }:
                // Already checked at the start of Plan.
                return;
            case AssignStmt:
            case RequireStmt:
            case LogStmt:
            case FailStmt:
                try
                {
                    ExecStmt(stmt, Globals);
                }
                catch (DeferToHookException)
                {
                    ScheduleBlock(HookKind.Raw, [stmt]);
                }
                return;
            default:
                ScheduleBlock(HookKind.Raw, [stmt]);
                return;
        }
    }

    #endregion

    #region Hooks

    /// <summary>Runs all blocks scheduled for the given hook.</summary>
    public void RunHook(HookKind hook)
    {
        CurrentHook = hook;
        if (IsPreview)
        {
            RecordHookSlots(hook);
        }
        IndexBase = [.. OrderedNodeIds().Where(id => !Created.Contains(id)).Select(id => (id, ClassOf(id)))];
        Stage.ScriptTime.Start();
        try
        {
            foreach (ScheduledBlock block in Schedule)
            {
                if (block.Hook != hook)
                {
                    continue;
                }
                Env env = hook == HookKind.EveryModel ? new Env(Globals, true) : Globals;
                WithContext(block.FromOn ? $"on {HookInfo.Name(hook)}" : null, () => ExecBlock(block.Body, env));
            }
        }
        catch (Exception ex) when (ex is not SwarmUserErrorException and not TaskCanceledException)
        {
            throw WrapError(ex);
        }
        finally
        {
            Stage.ScriptTime.Stop();
            CurrentHook = null;
            IndexBase = null;
        }
    }

    #endregion

    #region Statements

    /// <summary>Executes a list of statements.</summary>
    public void ExecBlock(List<Stmt> body, Env env)
    {
        foreach (Stmt stmt in body)
        {
            ExecStmt(stmt, env);
        }
    }

    /// <summary>Executes one statement.</summary>
    public void ExecStmt(Stmt stmt, Env env)
    {
        CurrentLine = stmt.Line;
        CheckTime();
        switch (stmt)
        {
            case OnStmt:
                throw new FlyPatchException("'on' blocks can only be used at the top level of the script (or inside a top-level 'if')");
            case AssignStmt assign:
                {
                    FlyValue value = Eval(assign.Value, env);
                    if (value.Kind == ValueKind.NodeSet)
                    {
                        if (value.NodeIds.Count == 1)
                        {
                            value = FlyValue.FromNode(value.NodeIds[0]);
                        }
                        else if (value.NodeIds.Count == 0)
                        {
                            value = FlyValue.Null;
                        }
                    }
                    env.Assign(assign.Name, value);
                    RecordName($"{assign.Name} =", value);
                    return;
                }
            case SlotAssignStmt slotAssign:
                SetSlot(slotAssign.Slot, Eval(slotAssign.Value, env));
                return;
            case ExprStmt exprStmt:
                Eval(exprStmt.Value, env);
                return;
            case SetStmt set:
                ExecSet(set, env);
                return;
            case RerouteStmt reroute:
                {
                    // Outside a branch, the way to give a slot another value is to write it. (In a branch, '@slot' is just the output it holds.)
                    if (reroute.From is SlotExpr fromSlot && BranchResults.Count == 0)
                    {
                        throw new FlyPatchException($"a slot can't be rerouted: to give '@{fromSlot.Name}' another value, write '@{fromSlot.Name} = ...' (or 'splice after @{fromSlot.Name}:' for a chain)");
                    }
                    FlyValue from = AsOutput(Eval(reroute.From, env), "reroute source");
                    FlyValue to = AsOutput(Eval(reroute.To, env), "reroute target");
                    Reroute(from, to, true);
                    return;
                }
            case SpliceStmt splice:
                ExecSplice(splice, env);
                return;
            case RemoveStmt remove:
                RemoveNodes(EvalNodeIds(remove.Target, env));
                return;
            case BypassStmt bypass:
                foreach (string id in EvalNodeIds(bypass.Target, env))
                {
                    Bypass(id, bypass.Via);
                }
                return;
            case SaveStmt save:
                {
                    FlyValue output = AsOutput(Eval(save.Value, env), "save");
                    string label = save.Label is null ? null : Eval(save.Label, env).ToDisplay();
                    SaveExtra(output, label);
                    return;
                }
            case IfStmt ifStmt:
                foreach (IfBranch branch in ifStmt.Branches)
                {
                    if (Eval(branch.Condition, env).IsTruthy())
                    {
                        ExecBlock(branch.Body, env);
                        return;
                    }
                }
                if (ifStmt.Else is not null)
                {
                    ExecBlock(ifStmt.Else, env);
                }
                return;
            case ForStmt forStmt:
                {
                    List<string> ids = EvalNodeIds(forStmt.Source, env);
                    foreach (string id in ids)
                    {
                        if (!G.Workflow.ContainsKey(id))
                        {
                            continue;
                        }
                        Env loopEnv = new(env, false);
                        loopEnv.Vars[forStmt.Var] = FlyValue.FromNode(id);
                        RecordName($"for {forStmt.Var}", FlyValue.FromNode(id));
                        WithContext($"for {forStmt.Var}", () => ExecBlock(forStmt.Body, loopEnv));
                        CurrentLine = forStmt.Line;
                    }
                    return;
                }
            case RequireStmt require:
                ExecRequire(require, env);
                return;
            case LogStmt log:
                {
                    FlyValue value = Eval(log.Message, env);
                    if (value.Kind == ValueKind.Node || value.Kind == ValueKind.NodeSet)
                    {
                        // Nodes are logged as their workflow JSON ('log *' logs the whole workflow).
                        JObject subset = [];
                        foreach (string id in value.Kind == ValueKind.Node ? [value.NodeId] : value.NodeIds)
                        {
                            subset[id] = G.Workflow[id].DeepClone();
                        }
                        LogInfo($"FlyPatch log (line {log.Line}, on {HookInfo.Name(CurrentHook ?? HookKind.Raw)}):\n{subset}");
                        if (IsPreview)
                        {
                            AddMessage("dump", FlyPatchAPI.StripLargeStrings(subset).ToString());
                        }
                        return;
                    }
                    CountSize(value.Size);
                    string text = value.ToDisplay();
                    LogInfo($"FlyPatch: {text}");
                    AddMessage("log", text);
                    return;
                }
            case FailStmt fail:
                throw new FlyPatchException(Eval(fail.Message, env).ToDisplay());
        }
        throw new FlyPatchException($"unsupported statement {stmt.GetType().Name}");
    }

    /// <summary>Executes a 'set' statement.</summary>
    public void ExecSet(SetStmt set, Env env)
    {
        List<string> ids = EvalNodeIds(set.Target, env);
        if (ids.Count == 0)
        {
            return;
        }
        string firstClass = ClassOf(ids[0]);
        List<(FieldAssign, FlyValue)> values = [];
        foreach (FieldAssign field in set.Fields)
        {
            CurrentLine = field.Line;
            values.Add((field, EvalForInput(field.Value, env, firstClass, field.Name)));
        }
        foreach (string id in ids)
        {
            // Dropdowns before their sub-inputs, which depend on the choice.
            NodeDef def = Info.Get(ClassOf(id));
            foreach ((FieldAssign field, FlyValue value) in values.OrderBy(v => def?.DepthOf(v.Item1.Name) ?? 0))
            {
                CurrentLine = field.Line;
                SetInput(id, field.Name, value);
            }
        }
        CurrentLine = set.Line;
    }

    /// <summary>Executes a 'splice' statement.</summary>
    public void ExecSplice(SpliceStmt splice, Env env)
    {
        SpliceDirection direction = splice.Direction;
        Expr targetExpr = splice.Target;
        string input = splice.Input;
        if (direction == SpliceDirection.Auto)
        {
            (direction, targetExpr, input) = ResolveSpliceDirection(splice.Target, env);
        }
        if (direction == SpliceDirection.After)
        {
            // 'splice after @slot:' (outside a branch) is a slot write: the chain builds on the slot's value and its end goes in the slot, as
            // '@slot = ...' would. Nodes already using the old value keep it: in a build stage those come from earlier stages or model loads,
            // eg the base model's patch on a LoRA node that the refiner's load shares, which mustn't get this load's patch too.
            string slot = BranchResults.Count == 0 ? (targetExpr as SlotExpr)?.Name : null;
            if (slot is not null)
            {
                CheckSlot(slot, true);
                FlyValue current = AsOutput(Eval(targetExpr, env), "splice");
                FlyValue end = RunSpliceChain(splice, env, current);
                if (end.NodeId != current.NodeId || end.OutputIndex != current.OutputIndex)
                {
                    WriteSlot(slot, end);
                }
                return;
            }
            FlyValue target = Eval(targetExpr, env);
            List<FlyValue> starts = [];
            if (target.Kind == ValueKind.NodeSet)
            {
                if (target.NodeIds.Count == 0 && !target.Optional)
                {
                    throw new FlyPatchException($"'{target.SelectorText}' matched no nodes");
                }
                foreach (string id in target.NodeIds)
                {
                    starts.Add(AsOutput(FlyValue.FromNode(id), "splice"));
                }
            }
            else
            {
                starts.Add(AsOutput(target, "splice"));
            }
            foreach (FlyValue start in starts)
            {
                FlyValue result = RunSpliceChain(splice, env, start);
                if (result.NodeId != start.NodeId || result.OutputIndex != start.OutputIndex)
                {
                    Reroute(start, result, false);
                }
            }
            return;
        }
        foreach (string id in EvalNodeIds(targetExpr, env))
        {
            JObject inputs = Inputs(id);
            NodeDef def = Info.Get(ClassOf(id));
            if (def is not null && !def.Inputs.ContainsKey(input) && !inputs.ContainsKey(input))
            {
                throw UnknownInputError(id, input, def);
            }
            FlyValue start = FlyValue.FromJson(inputs[input], G.Workflow);
            FlyValue result = RunSpliceChain(splice, env, start);
            CurrentLine = splice.Line;
            SetInput(id, input, result);
        }
    }

    /// <summary>
    /// For 'splice X:' without 'after'/'before': a node or one of its outputs means after, one of its inputs means before.
    /// Returns the direction and, for 'before', the node expression and the input name.
    /// </summary>
    public (SpliceDirection, Expr, string) ResolveSpliceDirection(Expr target, Env env)
    {
        if (target is not MemberExpr member || member.IsIndex || member.Mode == MemberMode.Out)
        {
            return (SpliceDirection.After, target, null);
        }
        if (member.Mode == MemberMode.In)
        {
            return (SpliceDirection.Before, member.Target, member.Member);
        }
        FlyValue owner = Eval(member.Target, env);
        if (owner.Kind == ValueKind.Map)
        {
            return (SpliceDirection.After, target, null);
        }
        List<string> ids = owner.Kind == ValueKind.NodeSet ? owner.NodeIds : (owner.IsGraphRef ? [owner.NodeId] : []);
        if (ids.Count == 0)
        {
            return (SpliceDirection.After, target, null);
        }
        string id = ids[0];
        NodeDef def = Info.Get(ClassOf(id));
        bool isInput = Inputs(id).ContainsKey(member.Member) || (def is not null && def.Inputs.ContainsKey(member.Member));
        bool isOutput = FindOutput(def, member.Member, false) >= 0 || (!isInput && FindOutput(def, member.Member, true) >= 0);
        if (isInput && isOutput)
        {
            throw new FlyPatchException($"'{member.Member}' is both an input and an output of {ClassOf(id)}; write 'splice after' (output) or 'splice before' (input)");
        }
        if (isInput)
        {
            return (SpliceDirection.Before, member.Target, member.Member);
        }
        if (isOutput)
        {
            return (SpliceDirection.After, target, null);
        }
        if (def is null)
        {
            throw new FlyPatchException($"can't tell whether '{member.Member}' is an input or an output of {ClassOf(id)} (no ComfyUI node info); write 'splice after' or 'splice before'");
        }
        throw UnknownOutputError(id, member.Member, def);
    }

    /// <summary>Runs a splice block's chain with '$in' bound to the start value, and returns the last line's output.</summary>
    public FlyValue RunSpliceChain(SpliceStmt splice, Env env, FlyValue start)
    {
        Env chainEnv = new(env, false);
        chainEnv.Vars["$in"] = start;
        chainEnv.Vars["$prev"] = start;
        FlyValue prev = start;
        foreach (Stmt line in splice.Body)
        {
            CurrentLine = line.Line;
            FlyValue value;
            if (line is AssignStmt assign)
            {
                value = Eval(assign.Value, chainEnv);
                chainEnv.Assign(assign.Name, value);
                WithContext("splice", () => RecordName($"{assign.Name} =", value));
            }
            else
            {
                value = Eval(((ExprStmt)line).Value, chainEnv);
            }
            prev = AsOutput(value, "splice line");
            chainEnv.Vars["$prev"] = prev;
        }
        CurrentLine = splice.Line;
        return prev;
    }

    /// <summary>The end of a "node isn't installed" error: the repository a 'require node ... from' line of the script names for it, or how to install it by hand.</summary>
    public string MissingNodeHint(string className)
    {
        string source = NodeSources.Find(string.Join("\n", Script.SourceLines)).FirstOrDefault(n => n.Node == className).Source;
        if (source is not null)
        {
            return $". It comes from {source}; the FlyPatch editor and the FlyPatch group say how to install it";
        }
        return ". Install its node pack (eg with ComfyUI-Manager in the Comfy Workflow tab), or add 'from \"<repository URL>\"' to a 'require node' line for it so FlyPatch can link to it";
    }

    /// <summary>Executes a 'require' statement.</summary>
    public void ExecRequire(RequireStmt require, Env env)
    {
        if (require.ModelClasses is not null)
        {
            T2IModel model = G.UserInput?.Get(T2IParamTypes.Model, null);
            if (model?.ModelClass is null)
            {
                Warn($"can't check 'require model_class': the selected model's class isn't known");
                return;
            }
            string mismatch = ModelClassCheck.Mismatch(require.ModelClasses, model);
            if (mismatch is not null)
            {
                throw new FlyPatchException(mismatch);
            }
            return;
        }
        foreach (Expr item in require.Items)
        {
            if (require.Nodes)
            {
                string className = Eval(item, env).ToDisplay();
                if (!Info.Available)
                {
                    Warn($"can't check 'require node \"{className}\"': no ComfyUI node info is available");
                    continue;
                }
                if (!Info.HasClass(className))
                {
                    throw new FlyPatchException($"this patch needs the node '{className}', which is not installed on the ComfyUI backend{Fuzzy.DidYouMean(Info.Suggest(className))}{MissingNodeHint(className)}");
                }
                continue;
            }
            if (!Eval(item, env).IsTruthy())
            {
                string text = CurrentLine - 1 < Script.SourceLines.Length ? Script.SourceLines[CurrentLine - 1].Trim() : "require";
                throw new FlyPatchException($"requirement not met: {text}");
            }
        }
    }

    #endregion
}
