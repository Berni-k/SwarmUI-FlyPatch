using FlyPatch.Lang;
using Newtonsoft.Json.Linq;
using SwarmUI.Builtin_ComfyUIBackend;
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

    /// <summary>The scope it runs in (a used script's own scope), or null for the global scope.</summary>
    public Env Env;

    /// <summary>The used script it comes from, or null for the main script.</summary>
    public UseContext Use;
}

/// <summary>A saved script run by 'use', with its own scope and param values.</summary>
public class UseContext
{
    /// <summary>The saved script's name, as written.</summary>
    public string Name;

    /// <summary>The parsed saved script.</summary>
    public Script Script;

    /// <summary>Line of the 'use' statement in the script that used it.</summary>
    public int UseLine;

    /// <summary>Line of the outermost 'use' in the main script (where the editor points for anything this script does).</summary>
    public int TopLine;

    /// <summary>The used script that used this one, or null if the main script did.</summary>
    public UseContext Parent;

    /// <summary>The saved script's own scope.</summary>
    public Env Env;

    /// <summary>Param values given in the 'use' statement.</summary>
    public Dictionary<string, FlyValue> Values = [];

    /// <summary>The params the saved script declared.</summary>
    public List<string> Declared = [];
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

    /// <summary>Comfy node info.</summary>
    public ObjectInfo Info = ObjectInfo.Current();

    /// <summary>Global variable scope.</summary>
    public Env Globals = new(null, true);

    /// <summary>Scheduled blocks, sorted by hook then source order after planning.</summary>
    public List<ScheduledBlock> Schedule = [];

    /// <summary>IDs of nodes created by this patch.</summary>
    public HashSet<string> Created = [];

    /// <summary>Swarm's (not patch-created) nodes when the current hook started, in node order, with their classes. Selector indexes count these (see <see cref="IndexPool"/>).</summary>
    public List<(string Id, string Class)> IndexBase;

    /// <summary>Creation order of patch-created nodes.</summary>
    public Dictionary<string, int> CreatedOrder = [];

    /// <summary>Nodes created or modified by this patch, mapped to the source line that last touched them.</summary>
    public Dictionary<string, int> Touched = [];

    /// <summary>Nodes removed by this patch, mapped to the source line that removed them.</summary>
    public Dictionary<string, int> Removed = [];

    /// <summary>True during the plan pass.</summary>
    public bool Planning = false;

    /// <summary>The hook currently running, or null.</summary>
    public HookKind? CurrentHook = null;

    /// <summary>Source line of the statement currently running (in the used script, while one runs).</summary>
    public int CurrentLine = 0;

    /// <summary>The used script currently running or being planned, or null for the main script.</summary>
    public UseContext CurrentUse = null;

    /// <summary>The main-script line responsible for what's running now: the current line, or the 'use' line while a used script runs. For the editor's per-line maps and messages.</summary>
    public int EffectiveLine => CurrentUse?.TopLine ?? CurrentLine;

    /// <summary>Source lines of the script currently running.</summary>
    public string[] CurrentSourceLines => CurrentUse?.Script.SourceLines ?? Script.SourceLines;

    /// <summary>Reads a saved script by name, for 'use' (null if there's none). Set by the extension.</summary>
    public static Func<string, string> ScriptLoader;

    /// <summary>Most nested 'use' levels.</summary>
    public const int MaxUseDepth = 16;

    /// <summary>Warnings already logged, to avoid spam from loops.</summary>
    public HashSet<string> WarnedOnce = [];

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
        int line = EffectiveLine;
        if (line <= 0 || id is null)
        {
            return;
        }
        if (!map.TryGetValue(line, out HashSet<string> set))
        {
            set = [];
            map[line] = set;
        }
        set.Add(id);
    }

    /// <summary>Records that the current line read from the node(s) a value refers to.</summary>
    public void NoteReference(FlyValue value)
    {
        if (value is null)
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
        if (context is null)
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
        if (Messages.Count < 500)
        {
            Messages.Add(new JObject() { ["kind"] = kind, ["line"] = EffectiveLine, ["text"] = CurrentUse is null ? text : $"(\"{CurrentUse.Name}\" line {CurrentLine}) {text}" });
        }
    }

    /// <summary>Records that an input of a node was changed on the current line. <paramref name="rewire"/> means only a connection changed (link to link, or a link added or removed), which the editor shows as "rewired"; any value change wins over that.</summary>
    public void MarkChanged(string id, string input, bool rewire)
    {
        Touch(id);
        if (Created.Contains(id))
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
    public static void AddToSet(Dictionary<string, HashSet<string>> map, string key, string value)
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
        string full = CurrentUse is null ? $"FlyPatch line {CurrentLine}: {message}" : $"FlyPatch (saved script \"{CurrentUse.Name}\" line {CurrentLine}): {message}";
        if (WarnedOnce.Add(full))
        {
            Logs.Warning(full);
            AddMessage("warning", message);
        }
    }

    /// <summary>Source line of the error that stopped this run, or 0.</summary>
    public int ErrorLine = 0;

    /// <summary>
    /// Turns an error inside a used script into an error at its 'use' line in the script that used it, quoting where it happened.
    /// Call once per level, innermost first.
    /// </summary>
    public FlyPatchException InUse(UseContext use, Exception ex)
    {
        FlyPatchException inner = ex as FlyPatchException ?? new FlyPatchException(ex is SwarmReadableErrorException ? ex.Message : $"internal error: {ex.Message}");
        if (inner.Line <= 0)
        {
            inner.Line = CurrentLine;
        }
        if (ex is not FlyPatchException and not SwarmReadableErrorException)
        {
            Logs.Error($"FlyPatch internal error in saved script \"{use.Name}\" line {inner.Line}: {ex.ReadableString()}");
        }
        string[] lines = use.Script.SourceLines;
        string source = inner.Line > 0 && inner.Line - 1 < lines.Length ? $"\n    > {lines[inner.Line - 1].Trim()}  (in \"{use.Name}\")" : "";
        return new FlyPatchException($"in saved script \"{use.Name}\" line {inner.Line}: {inner.Message}{source}", use.UseLine, 0);
    }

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
            return new SwarmUserErrorException(fpe.Format(Script.SourceLines));
        }
        if (ex is SwarmReadableErrorException)
        {
            return new SwarmUserErrorException(new FlyPatchException(ex.Message, CurrentLine, 0).Format(Script.SourceLines));
        }
        Logs.Error($"FlyPatch internal error at line {CurrentLine}: {ex.ReadableString()}");
        return new SwarmUserErrorException(new FlyPatchException($"internal error: {ex.Message}", CurrentLine, 0).Format(Script.SourceLines));
    }

    #region Planning

    /// <summary>Runs the plan pass: evaluates top-level conditions and constants, and schedules everything else into hooks.</summary>
    public void Plan()
    {
        Planning = true;
        try
        {
            foreach (Stmt stmt in Script.Statements)
            {
                PlanStmt(stmt, Globals);
            }
        }
        catch (Exception ex) when (ex is not SwarmUserErrorException)
        {
            throw WrapError(ex);
        }
        finally
        {
            Planning = false;
        }
        Schedule = [.. Schedule.OrderBy(b => (int)b.Hook).ThenBy(b => b.Sequence)];
    }

    /// <summary>Adds statements to the schedule, to run in the given scope (and as part of the used script being planned, if any).</summary>
    public void ScheduleBlock(HookKind hook, List<Stmt> body, Env env, bool fromOn = false)
    {
        Schedule.Add(new ScheduledBlock() { Hook = hook, Sequence = Schedule.Count, Body = body, FromOn = fromOn, Env = env == Globals ? null : env, Use = CurrentUse });
    }

    /// <summary>Plans one top-level statement of the main script or of a used script, in that script's scope.</summary>
    public void PlanStmt(Stmt stmt, Env env)
    {
        CurrentLine = stmt.Line;
        switch (stmt)
        {
            case OnStmt on:
                ScheduleBlock(on.Hook, on.Body, env, true);
                return;
            case IfStmt ifStmt:
                foreach (IfBranch branch in ifStmt.Branches)
                {
                    CurrentLine = branch.Condition.Line > 0 ? branch.Condition.Line : stmt.Line;
                    FlyValue cond;
                    try
                    {
                        cond = Eval(branch.Condition, env);
                    }
                    catch (DeferToHookException)
                    {
                        throw new FlyPatchException("a top-level 'if' is decided before the workflow is built, so its condition can't look at nodes or slots; move this 'if' inside an 'on' block");
                    }
                    if (cond.IsTruthy())
                    {
                        foreach (Stmt inner in branch.Body)
                        {
                            PlanStmt(inner, env);
                        }
                        return;
                    }
                }
                if (ifStmt.Else is not null)
                {
                    foreach (Stmt inner in ifStmt.Else)
                    {
                        PlanStmt(inner, env);
                    }
                }
                return;
            case ParamStmt param:
                PlanParam(param, env);
                return;
            case UseStmt use:
                PlanUse(use, env);
                return;
            case AssignStmt:
            case RequireStmt:
            case LogStmt:
            case FailStmt:
                try
                {
                    ExecStmt(stmt, env);
                }
                catch (DeferToHookException)
                {
                    ScheduleBlock(HookKind.Raw, [stmt], env);
                }
                return;
            default:
                ScheduleBlock(HookKind.Raw, [stmt], env);
                return;
        }
    }

    /// <summary>Sets a 'param' variable: the value the 'use' statement gave (checked against the param), or the default.</summary>
    public void PlanParam(ParamStmt param, Env env)
    {
        FlyValue value = param.Default;
        if (CurrentUse is not null)
        {
            CurrentUse.Declared.Add(param.Name);
            if (CurrentUse.Values.TryGetValue(param.Name, out FlyValue given))
            {
                value = CheckParamValue(param, given);
            }
        }
        env.Vars[param.Name] = value;
    }

    /// <summary>Checks a value given for a param against its type, range and choices. Returns it (a whole float for an integer param becomes an integer).</summary>
    public static FlyValue CheckParamValue(ParamStmt param, FlyValue value)
    {
        if (param.Default.IsNumber)
        {
            if (!value.IsNumber)
            {
                throw new FlyPatchException($"param '{param.Name}' takes a number, not a {value.TypeName}");
            }
            if (param.Default.Kind == ValueKind.Int && value.Kind == ValueKind.Float)
            {
                if (value.FloatValue != Math.Floor(value.FloatValue))
                {
                    throw new FlyPatchException($"param '{param.Name}' takes a whole number, not {value.ToDisplay()}");
                }
                value = FlyValue.FromInt((long)value.FloatValue);
            }
            if (param.Min is not null && (value.AsDouble < param.Min.AsDouble || value.AsDouble > param.Max.AsDouble))
            {
                throw new FlyPatchException($"param '{param.Name}' must be between {param.Min.ToDisplay()} and {param.Max.ToDisplay()}, not {value.ToDisplay()}");
            }
        }
        else if (value.Kind != param.Default.Kind)
        {
            throw new FlyPatchException($"param '{param.Name}' takes a {param.Default.TypeName}, not a {value.TypeName}");
        }
        if (param.Choices is not null && !param.Choices.Any(c => ValuesEqual(c, value)))
        {
            throw new FlyPatchException($"param '{param.Name}' must be one of {string.Join(", ", param.Choices.Select(c => c.ToDisplay()))}, not {value.ToDisplay()}");
        }
        return value;
    }

    /// <summary>
    /// Plans a saved script at this point, in its own scope (it sees the using script's names, but its own stay inside),
    /// with the param values the 'use' statement gives. Errors inside it point at the 'use' line.
    /// </summary>
    public void PlanUse(UseStmt use, Env env)
    {
        int depth = 0;
        for (UseContext outer = CurrentUse; outer is not null; outer = outer.Parent)
        {
            depth++;
            if (string.Equals(outer.Name, use.Name, StringComparison.OrdinalIgnoreCase))
            {
                throw new FlyPatchException($"saved script \"{use.Name}\" ends up using itself");
            }
        }
        if (depth >= MaxUseDepth)
        {
            throw new FlyPatchException($"too many nested 'use' statements (more than {MaxUseDepth})");
        }
        string text = ScriptLoader?.Invoke(use.Name) ?? throw new FlyPatchException($"there's no saved script named \"{use.Name}\"");
        UseContext context = new() { Name = use.Name, UseLine = use.Line, TopLine = CurrentUse?.TopLine ?? use.Line, Parent = CurrentUse, Env = new Env(Globals, true) };
        foreach (FieldAssign field in use.Fields)
        {
            CurrentLine = field.Line;
            try
            {
                context.Values[field.Name] = Eval(field.Value, env);
            }
            catch (DeferToHookException)
            {
                throw new FlyPatchException($"the value for '{field.Name}' is needed before the workflow is built, so it can't look at nodes or slots");
            }
        }
        UseContext outerUse = CurrentUse;
        CurrentUse = context;
        try
        {
            context.Script = ScriptCache.Get(text);
            foreach (Stmt stmt in context.Script.Statements)
            {
                PlanStmt(stmt, context.Env);
            }
        }
        catch (Exception ex) when (ex is not DeferToHookException)
        {
            context.Script ??= new Script() { SourceLines = text.Split('\n') };
            throw InUse(context, ex);
        }
        finally
        {
            CurrentUse = outerUse;
            CurrentLine = use.Line;
        }
        List<string> unknown = [.. context.Values.Keys.Where(k => !context.Declared.Contains(k))];
        if (unknown.Count > 0)
        {
            string declared = context.Declared.Count == 0 ? "it has none" : $"it has: {string.Join(", ", context.Declared)}";
            throw new FlyPatchException($"saved script \"{use.Name}\" has no param '{unknown[0]}' ({declared})");
        }
    }

    #endregion

    #region Hooks

    /// <summary>Runs all blocks scheduled for the given hook.</summary>
    public void RunHook(HookKind hook)
    {
        CurrentHook = hook;
        RecordHookSlots(hook);
        IndexBase = [.. OrderedNodeIds().Where(id => !Created.Contains(id)).Select(id => (id, ClassOf(id)))];
        try
        {
            foreach (ScheduledBlock block in Schedule)
            {
                if (block.Hook != hook)
                {
                    continue;
                }
                Env scope = block.Env ?? Globals;
                Env env = hook == HookKind.EveryModel ? new Env(scope, true) : scope;
                CurrentUse = block.Use;
                try
                {
                    WithContext(block.Use is null ? null : $"use \"{block.Use.Name}\"", () => WithContext(block.FromOn ? $"on {HookInfo.Name(hook)}" : null, () => ExecBlock(block.Body, env)));
                }
                catch (Exception ex) when (block.Use is not null && ex is not SwarmUserErrorException)
                {
                    Exception wrapped = ex;
                    for (UseContext use = block.Use; use is not null; use = use.Parent)
                    {
                        CurrentUse = use;
                        wrapped = InUse(use, wrapped);
                    }
                    throw wrapped;
                }
                finally
                {
                    CurrentUse = null;
                }
            }
        }
        catch (Exception ex) when (ex is not SwarmUserErrorException)
        {
            throw WrapError(ex);
        }
        finally
        {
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
                        Logs.Info($"FlyPatch log (line {log.Line}, on {HookInfo.Name(CurrentHook ?? HookKind.Raw)}):\n{subset}");
                        AddMessage("dump", FlyPatchAPI.StripLargeStrings(subset).ToString());
                        return;
                    }
                    string text = value.ToDisplay();
                    Logs.Info($"FlyPatch: {text}");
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
            foreach ((FieldAssign field, FlyValue value) in values)
            {
                CurrentLine = field.Line;
                SetInput(id, field.Name, value);
            }
        }
        CurrentLine = set.Line;
        G.UsedInputs = null;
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
        G.UsedInputs = null;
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

    /// <summary>Executes a 'require' statement.</summary>
    public void ExecRequire(RequireStmt require, Env env)
    {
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
                    throw new FlyPatchException($"this patch needs the node '{className}', which is not installed on the ComfyUI backend (is a custom node pack missing?){Fuzzy.DidYouMean(Info.Suggest(className))}");
                }
                continue;
            }
            if (!Eval(item, env).IsTruthy())
            {
                string text = CurrentLine - 1 < CurrentSourceLines.Length ? CurrentSourceLines[CurrentLine - 1].Trim() : "require";
                throw new FlyPatchException($"requirement not met: {text}");
            }
        }
    }

    #endregion
}
