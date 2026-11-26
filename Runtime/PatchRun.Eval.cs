using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using FlyPatch.Lang;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Text2Image;

namespace FlyPatch.Runtime;

public partial class PatchRun
{
    /// <summary>Class of the node whose input is currently being evaluated (for model() context), or null.</summary>
    public string ContextClass;

    /// <summary>Name of the input currently being evaluated (for model() context), or null.</summary>
    public string ContextInput;

    /// <summary>The node a selector filter is currently being evaluated against, or null.</summary>
    public string FilterNode;

    /// <summary>Throws <see cref="DeferToHookException"/> during planning, since the workflow doesn't exist yet.</summary>
    public void RequireGraph()
    {
        if (Planning)
        {
            throw DeferToHookException.Instance;
        }
    }

    /// <summary>Evaluates an expression as the value of a specific node input, so that model() knows its context.</summary>
    public FlyValue EvalForInput(Expr expr, Env env, string className, string inputName)
    {
        string oldClass = ContextClass, oldInput = ContextInput;
        ContextClass = className;
        ContextInput = inputName;
        try
        {
            return Eval(expr, env);
        }
        finally
        {
            ContextClass = oldClass;
            ContextInput = oldInput;
        }
    }

    /// <summary>
    /// How deep the evaluation of an expression may go, so a pathological script can't overflow the stack (which would end the whole server process).
    /// The parser's <see cref="Parser.MaxNesting"/> only limits nested syntax, not long chains like '1 + 1 + 1 + ...' or 'a.b.c', which also evaluate one inside the other.
    /// </summary>
    public const int MaxEvalDepth = 200;

    /// <summary>How deep the evaluation currently is.</summary>
    public int EvalDepth = 0;

    /// <summary>Evaluates an expression, failing past <see cref="MaxEvalDepth"/> (or when the thread's stack runs low before that), or when the time is up (see <see cref="CheckTime"/>).</summary>
    public FlyValue Eval(Expr expr, Env env)
    {
        EvalDepth++;
        try
        {
            if (EvalDepth > MaxEvalDepth || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
            {
                throw new FlyPatchException("this expression is too long or too deeply nested; split it up with names");
            }
            CheckTime();
            return EvalExpr(expr, env);
        }
        finally
        {
            EvalDepth--;
        }
    }

    /// <summary>Evaluates an expression by its kind. Only for <see cref="Eval"/>, which checks the depth.</summary>
    public FlyValue EvalExpr(Expr expr, Env env)
    {
        switch (expr)
        {
            case LiteralExpr lit:
                return lit.Value;
            case ListExpr list:
                {
                    FlyValue built = FlyValue.FromList([.. list.Items.Select(i => Eval(i, env))]);
                    CountBuilt(built.Size);
                    return built;
                }
            case ObjectExpr obj:
                {
                    FlyValue built = FlyValue.FromObject([.. obj.Fields.Select(f => (f.Name, Eval(f.Value, env)))]);
                    CountBuilt(built.Size);
                    return built;
                }
            case NameExpr name:
                return EvalName(name, env, false);
            case BuiltinExpr builtin:
                return GetBuiltin(builtin.Name, env);
            case SlotExpr slot:
                {
                    FlyValue slotValue = GetSlot(slot.Name);
                    NoteReference(slotValue);
                    return slotValue;
                }
            case SelectorExpr sel:
                return EvalSelector(sel, env, false);
            case NodeLiteralExpr nodeLit:
                return CreateNodeFromLiteral(nodeLit, env);
            case BranchExpr branch:
                return EvalBranch(branch, env);
            case MemberExpr member:
                return EvalMember(member, env);
            case CallExpr call:
                return CallFunction(call, env);
            case UnaryExpr unary:
                {
                    FlyValue operand = Eval(unary.Operand, env);
                    if (unary.Op == "not")
                    {
                        return FlyValue.FromBool(!operand.IsTruthy());
                    }
                    if (operand.Kind == ValueKind.Int)
                    {
                        return FlyValue.FromInt(-operand.IntValue);
                    }
                    if (operand.Kind == ValueKind.Float)
                    {
                        return FlyValue.FromFloat(-operand.FloatValue);
                    }
                    throw new FlyPatchException($"can't negate a {operand.TypeName}");
                }
            case BinaryExpr binary:
                return EvalBinary(binary, env);
            case NewFilterExpr:
                return FlyValue.FromBool(FilterNode is not null && Created.Contains(FilterNode));
            case HasFilterExpr has:
                return FlyValue.FromBool(FilterNode is not null && Inputs(FilterNode).ContainsKey(has.Input));
            case FromFilterExpr from:
                {
                    string node = FilterNode;
                    HashSet<string> sources = [.. EvalFilterTarget(from.Source, env)];
                    foreach (JProperty prop in Inputs(node).Properties())
                    {
                        if (FlyValue.IsLinkArray(prop.Value, G.Workflow) && sources.Contains($"{prop.Value[0]}"))
                        {
                            return FlyValue.True;
                        }
                    }
                    return FlyValue.False;
                }
            case ToFilterExpr to:
                {
                    string node = FilterNode;
                    foreach (string dest in EvalFilterTarget(to.Dest, env))
                    {
                        foreach (JProperty prop in Inputs(dest).Properties())
                        {
                            if (FlyValue.IsLinkArray(prop.Value, G.Workflow) && $"{prop.Value[0]}" == node)
                            {
                                return FlyValue.True;
                            }
                        }
                    }
                    return FlyValue.False;
                }
            case InFilterExpr inFilter:
                {
                    string node = FilterNode;
                    foreach (string target in EvalFilterTarget(inFilter.Target, env))
                    {
                        if (AncestorsOf(G.Workflow, target).Contains(node))
                        {
                            return FlyValue.True;
                        }
                    }
                    return FlyValue.False;
                }
        }
        throw new FlyPatchException($"unsupported expression {expr.GetType().Name}");
    }

    /// <summary>
    /// The node IDs a filter's 'from', 'to' or 'in' names. It's evaluated as anywhere else (names are variables or classes), not against the node
    /// being filtered, whose inputs bare names otherwise read. No match is no node, not an error.
    /// </summary>
    public List<string> EvalFilterTarget(Expr target, Env env)
    {
        string oldFilter = FilterNode;
        FilterNode = null;
        try
        {
            return EvalNodeIds(target, env, true);
        }
        finally
        {
            FilterNode = oldFilter;
        }
    }

    /// <summary>Evaluates a bare name: a variable, a filter node's input, or a class selector.</summary>
    public FlyValue EvalName(NameExpr name, Env env, bool forceOptional)
    {
        if (FilterNode is not null)
        {
            JObject inputs = Inputs(FilterNode);
            if (inputs.ContainsKey(name.Name))
            {
                return FlyValue.FromJson(inputs[name.Name], G.Workflow);
            }
            NodeDef filterDef = Info.Get(ClassOf(FilterNode));
            if (filterDef is not null && filterDef.Inputs.ContainsKey(name.Name))
            {
                return FlyValue.Null;
            }
        }
        if (env.TryGet(name.Name, out FlyValue value))
        {
            NoteReference(value);
            NoteSpan(name, value);
            return value;
        }
        RequireGraph();
        SelectorExpr sel = new() { Classes = [name.Name], Line = name.Line, Col = name.Col, Optional = forceOptional };
        List<string> ids = MatchSelector(sel, env);
        if (ids.Count == 0 && !forceOptional)
        {
            if (Info.Available && !Info.HasClass(name.Name))
            {
                List<string> suggestions = Fuzzy.Closest(name.Name, env.AllNames().Where(n => !n.StartsWith('$')).Concat(Info.Raw.Keys), 3);
                throw new FlyPatchException($"unknown name or node class '{name.Name}'{Fuzzy.DidYouMean(suggestions)}");
            }
            throw new FlyPatchException($"there is no '{name.Name}' node in the workflow at this point (on {HookInfo.Name(CurrentHook ?? HookKind.Raw)}); add '?' to make it optional");
        }
        FlyValue result = FlyValue.FromNodeSet(ids, forceOptional, name.Name);
        NoteSpan(name, result);
        return result;
    }

    /// <summary>For the editor's hover highlight: which nodes each selector or name in the script stood for, by "line:col", with its end column.</summary>
    public Dictionary<string, (int EndCol, HashSet<string> Ids)> Spans = [];

    /// <summary>Records the nodes a selector or name evaluated to (over all the times it ran), for the editor's hover highlight.</summary>
    public void NoteSpan(Expr expr, FlyValue value)
    {
        if (!IsPreview || expr.EndCol <= 0 || FilterNode is not null || value is null)
        {
            return;
        }
        IEnumerable<string> ids = value.Kind switch
        {
            ValueKind.Node or ValueKind.Output => [value.NodeId],
            ValueKind.NodeSet => value.NodeIds,
            _ => null
        };
        if (ids is null)
        {
            return;
        }
        string key = $"{expr.Line}:{expr.Col}";
        if (!Spans.TryGetValue(key, out (int EndCol, HashSet<string> Ids) span))
        {
            span = (expr.EndCol, []);
            Spans[key] = span;
        }
        span.Ids.UnionWith(ids);
    }

    #region Selectors

    /// <summary>Sort key for node order: Swarm's fixed IDs (below 100), then dynamic IDs, then non-numeric IDs.</summary>
    public static (int Group, long Number) NodeOrderKey(string id)
    {
        if (long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out long num))
        {
            return (num < 100 ? 0 : 1, num);
        }
        return (2, 0);
    }

    /// <summary>Puts node IDs in node order (<see cref="NodeOrderKey"/>, ties by ID). IDs in <paramref name="createdOrder"/> (patch-created nodes) come last, in creation order.</summary>
    public static List<string> OrderNodeIds(IEnumerable<string> ids, Dictionary<string, int> createdOrder = null)
    {
        return [.. ids.OrderBy(id => createdOrder is not null && createdOrder.TryGetValue(id, out int order) ? (3, order) : NodeOrderKey(id)).ThenBy(id => id, StringComparer.Ordinal)];
    }

    /// <summary>All workflow node IDs, in node order: Swarm's fixed IDs, then dynamic IDs, then patch-created nodes.</summary>
    public List<string> OrderedNodeIds()
    {
        return OrderNodeIds(G.Workflow.Properties().Select(p => p.Name), CreatedOrder);
    }

    /// <summary>Returns true if the class matches one of the selector's class patterns.</summary>
    public static bool ClassMatches(string className, List<string> patterns)
    {
        foreach (string pattern in patterns)
        {
            if (pattern == "*" || pattern == className)
            {
                return true;
            }
            if ((pattern.Contains('*') || pattern.Contains('?')) && ModelResolver.GlobToRegex(pattern).IsMatch(className))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Finds the node IDs a selector matches (ignoring its optional flag).</summary>
    public List<string> MatchSelector(SelectorExpr sel, Env env)
    {
        RequireGraph();
        List<string> matches;
        if (sel.NodeId is not null)
        {
            matches = G.Workflow.ContainsKey(sel.NodeId) ? [sel.NodeId] : [];
        }
        else
        {
            matches = [.. OrderedNodeIds().Where(id => ClassMatches(ClassOf(id), sel.Classes))];
        }
        if (sel.Filters.Count > 0)
        {
            string oldFilter = FilterNode;
            try
            {
                List<string> filtered = [];
                foreach (string id in matches)
                {
                    FilterNode = id;
                    bool pass = true;
                    foreach (Expr filter in sel.Filters)
                    {
                        if (!Eval(filter, env).IsTruthy())
                        {
                            pass = false;
                            break;
                        }
                    }
                    if (pass)
                    {
                        filtered.Add(id);
                    }
                }
                matches = filtered;
            }
            finally
            {
                FilterNode = oldFilter;
            }
        }
        if (sel.Index != IndexKind.None)
        {
            List<string> pool = IndexPool(sel, matches);
            string picked = null;
            switch (sel.Index)
            {
                case IndexKind.First:
                    picked = pool.Count > 0 ? pool[0] : null;
                    break;
                case IndexKind.Last:
                    picked = pool.Count > 0 ? pool[^1] : null;
                    break;
                case IndexKind.Expr:
                    {
                        string oldFilter = FilterNode;
                        FilterNode = null;
                        FlyValue index = Eval(sel.IndexExpr, env);
                        FilterNode = oldFilter;
                        if (index.Kind != ValueKind.Int)
                        {
                            throw new FlyPatchException($"selector index must be an integer, 'first' or 'last', not a {index.TypeName}");
                        }
                        long i = index.IntValue < 0 ? pool.Count + index.IntValue : index.IntValue;
                        picked = i >= 0 && i < pool.Count ? pool[(int)i] : null;
                        break;
                    }
            }
            // A position whose node the patch already removed matches nothing.
            matches = picked is not null && G.Workflow.ContainsKey(picked) ? [picked] : [];
        }
        foreach (string id in matches)
        {
            NoteLine(LineReferenced, id);
        }
        return matches;
    }

    /// <summary>
    /// The nodes an index ('[first]', '[last]', '[n]') counts, in order: Swarm's nodes as they were when the hook started (see <see cref="IndexBase"/>),
    /// so positions don't shift when the patch adds or removes nodes. Removed ones keep their place (for selectors without filters), and nodes Swarm
    /// added since (eg a decode for reading '@image') come after. When the selector only matches patch-created nodes (eg 'X(new)[0]'), those are counted, in creation order.
    /// </summary>
    public List<string> IndexPool(SelectorExpr sel, List<string> matches)
    {
        if (matches.Count > 0 && matches.All(Created.Contains))
        {
            return matches;
        }
        HashSet<string> matching = [.. matches.Where(id => !Created.Contains(id))];
        List<(string Id, string Class)> indexBase = IndexBase ?? [.. OrderedNodeIds().Where(id => !Created.Contains(id)).Select(id => (id, ClassOf(id)))];
        HashSet<string> inBase = [.. indexBase.Select(b => b.Id)];
        bool plain = sel.NodeId is null && sel.Filters.Count == 0;
        List<string> pool = [];
        foreach ((string id, string className) in indexBase)
        {
            if (matching.Contains(id) || (plain && !G.Workflow.ContainsKey(id) && ClassMatches(className, sel.Classes)))
            {
                pool.Add(id);
            }
        }
        pool.AddRange(matches.Where(id => !Created.Contains(id) && !inBase.Contains(id)));
        return pool;
    }

    /// <summary>Evaluates a selector expression to a node set, failing on no matches unless optional.</summary>
    public FlyValue EvalSelector(SelectorExpr sel, Env env, bool forceOptional)
    {
        List<string> matches = MatchSelector(sel, env);
        bool optional = sel.Optional || forceOptional;
        if (matches.Count == 0 && !optional)
        {
            if (sel.NodeId is null && sel.Classes.Count == 1 && !sel.Classes[0].Contains('*') && !sel.Classes[0].Contains('?') && Info.Available && !Info.HasClass(sel.Classes[0]))
            {
                throw new FlyPatchException($"node class '{sel.Classes[0]}' is not installed on the ComfyUI backend{Fuzzy.DidYouMean(Info.Suggest(sel.Classes[0]))}{MissingNodeHint(sel.Classes[0])}");
            }
            throw new FlyPatchException($"'{sel.Describe()}' matched no nodes at this point (on {HookInfo.Name(CurrentHook ?? HookKind.Raw)}); add '?' to make it optional");
        }
        FlyValue result = FlyValue.FromNodeSet(matches, optional, sel.Describe());
        NoteSpan(sel, result);
        return result;
    }

    /// <summary>Evaluates an expression used where node(s) are expected (set, remove, for, ...), returning the IDs.</summary>
    /// <param name="expr">The expression.</param>
    /// <param name="env">Scope.</param>
    /// <param name="forceOptional">If true, no matches is never an error.</param>
    public List<string> EvalNodeIds(Expr expr, Env env, bool forceOptional = false)
    {
        RequireGraph();
        FlyValue value;
        if (expr is LiteralExpr lit && lit.Value.Kind == ValueKind.String)
        {
            value = EvalSelector(new SelectorExpr() { Classes = [lit.Value.StringValue], Line = lit.Line, Col = lit.Col }, env, forceOptional);
        }
        else if (expr is SelectorExpr sel)
        {
            value = EvalSelector(sel, env, forceOptional);
        }
        else if (expr is NameExpr name)
        {
            value = EvalName(name, env, forceOptional);
        }
        else
        {
            value = Eval(expr, env);
        }
        switch (value.Kind)
        {
            case ValueKind.Node:
                return [value.NodeId];
            case ValueKind.Output:
                return [value.NodeId];
            case ValueKind.NodeSet:
                return value.NodeIds;
            case ValueKind.Null:
                if (forceOptional)
                {
                    return [];
                }
                throw new FlyPatchException("expected node(s), got null");
        }
        throw new FlyPatchException($"expected node(s), got a {value.TypeName}");
    }

    /// <summary>Converts a value to a single node ID. Returns null for an empty optional selection.</summary>
    public string AsSingleNode(FlyValue value, string context)
    {
        switch (value.Kind)
        {
            case ValueKind.Node:
            case ValueKind.Output:
                return value.NodeId;
            case ValueKind.NodeSet:
                if (value.NodeIds.Count == 1)
                {
                    return value.NodeIds[0];
                }
                if (value.NodeIds.Count == 0)
                {
                    if (value.Optional)
                    {
                        return null;
                    }
                    throw new FlyPatchException($"'{value.SelectorText}' matched no nodes");
                }
                throw new FlyPatchException($"'{value.SelectorText}' matched {value.NodeIds.Count} nodes, but {context} needs exactly one; add [first], [last] or a filter");
        }
        throw new FlyPatchException($"{context} needs a node, got a {value.TypeName}");
    }

    /// <summary>Converts a value to an output reference (nodes mean their first output).</summary>
    public FlyValue AsOutput(FlyValue value, string context)
    {
        if (value.Kind == ValueKind.Output)
        {
            return value;
        }
        if (value.Kind == ValueKind.Node || value.Kind == ValueKind.NodeSet)
        {
            string id = AsSingleNode(value, context);
            if (id is null)
            {
                throw new FlyPatchException($"{context} needs a node output, but the optional selector matched nothing");
            }
            NodeDef def = Info.Get(ClassOf(id));
            if (def is not null && def.OutputTypes.Count == 0)
            {
                throw new FlyPatchException($"node #{id} ({ClassOf(id)}) has no outputs");
            }
            return FlyValue.FromOutput(id, 0);
        }
        throw new FlyPatchException($"{context} needs a node output, got a {value.TypeName}");
    }

    #endregion

    #region Members

    /// <summary>Evaluates 'target.member'.</summary>
    public FlyValue EvalMember(MemberExpr member, Env env)
    {
        FlyValue target = Eval(member.Target, env);
        if (target.Kind == ValueKind.Map)
        {
            FlyValue result = target.MapLookup(member.Member);
            if (result is null)
            {
                throw new FlyPatchException($"'${target.MapName}' has no member '{member.Member}'");
            }
            return result;
        }
        if (target.Kind == ValueKind.Object)
        {
            FlyValue entry = target.ObjectLookup(member.Member);
            if (entry is null)
            {
                string keys = target.ObjectEntries.Count == 0 ? "none" : string.Join(", ", target.ObjectEntries.Select(e => e.Key));
                throw new FlyPatchException($"the object has no key '{member.Member}'{Fuzzy.DidYouMean(Fuzzy.Closest(member.Member, target.ObjectEntries.Select(e => e.Key), 3))}. Keys: {keys}");
            }
            return entry;
        }
        if (target.Kind == ValueKind.Null)
        {
            throw new FlyPatchException($"can't access '.{member.Member}' on null");
        }
        string id = AsSingleNode(target, $"'.{member.Member}'");
        if (id is null)
        {
            return FlyValue.Null;
        }
        return ResolvePort(id, member.Member, member.Mode, member.IsIndex);
    }

    /// <summary>Resolves '.member' on a node to an output reference or an input's current value.</summary>
    public FlyValue ResolvePort(string id, string member, MemberMode mode, bool isIndex)
    {
        string className = ClassOf(id);
        NodeDef def = Info.Get(className);
        JObject inputs = Inputs(id);
        if (isIndex)
        {
            int index = int.Parse(member, CultureInfo.InvariantCulture);
            if (def is not null && index >= def.OutputTypes.Count)
            {
                throw new FlyPatchException($"node #{id} ({className}) has {def.OutputTypes.Count} output(s), so there is no output {index}");
            }
            return FlyValue.FromOutput(id, index);
        }
        bool isInput = inputs.ContainsKey(member) || (def is not null && def.Inputs.ContainsKey(member));
        if (mode == MemberMode.In)
        {
            if (!isInput)
            {
                throw UnknownInputError(id, member, def);
            }
            return FlyValue.FromJson(inputs[member], G.Workflow);
        }
        int outIndex = FindOutput(def, member, false);
        if (mode == MemberMode.Out)
        {
            if (outIndex < 0)
            {
                outIndex = FindOutput(def, member, true);
            }
            if (outIndex < 0)
            {
                throw UnknownOutputError(id, member, def);
            }
            return FlyValue.FromOutput(id, outIndex);
        }
        if (outIndex >= 0 && isInput)
        {
            throw new FlyPatchException($"'{member}' is both an output and an input of {className}; write '.out.{member}' or '.in.{member}'");
        }
        if (outIndex >= 0)
        {
            return FlyValue.FromOutput(id, outIndex);
        }
        if (isInput)
        {
            return FlyValue.FromJson(inputs[member], G.Workflow);
        }
        outIndex = FindOutput(def, member, true);
        if (outIndex >= 0)
        {
            return FlyValue.FromOutput(id, outIndex);
        }
        if (def is null)
        {
            throw new FlyPatchException($"can't resolve '.{member}' on {className}: no ComfyUI node info is available, so use an output index like '.0'");
        }
        throw UnknownOutputError(id, member, def);
    }

    /// <summary>Finds an output by name, then by type. Returns -1 if not found.</summary>
    /// <param name="def">The node definition.</param>
    /// <param name="member">The output name or type.</param>
    /// <param name="ignoreCase">If true, compare case-insensitively (used only as a fallback, so that eg 'lora.model' means the input, not the MODEL output).</param>
    public static int FindOutput(NodeDef def, string member, bool ignoreCase)
    {
        if (def is null)
        {
            return -1;
        }
        StringComparison comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        int index = def.OutputNames.FindIndex(n => string.Equals(n, member, comparison));
        if (index >= 0)
        {
            return index;
        }
        return def.OutputTypes.FindIndex(n => string.Equals(n, member, comparison));
    }

    /// <summary>Error for an unknown output name.</summary>
    public FlyPatchException UnknownOutputError(string id, string member, NodeDef def)
    {
        string className = ClassOf(id);
        string outputs = def is null || def.OutputNames.Count == 0 ? "none" : string.Join(", ", def.OutputNames.Select((n, i) => $"{n} ({def.OutputTypes[i]})"));
        List<string> inputNames = def?.Inputs.Keys.ToList() ?? [];
        List<string> suggestions = Fuzzy.Closest(member, (def?.OutputNames ?? []).Concat(inputNames), 3);
        return new FlyPatchException($"node #{id} ({className}) has no output or input named '{member}'{Fuzzy.DidYouMean(suggestions)}. Outputs: {outputs}");
    }

    /// <summary>Error for an unknown input name.</summary>
    public FlyPatchException UnknownInputError(string id, string input, NodeDef def)
    {
        string className = ClassOf(id);
        List<string> names = def?.Inputs.Keys.ToList() ?? [.. Inputs(id).Properties().Select(p => p.Name)];
        string listing = names.Count <= 12 ? $" Inputs: {string.Join(", ", names)}" : "";
        return new FlyPatchException($"{className} has no input named '{input}'{Fuzzy.DidYouMean(Fuzzy.Closest(input, names, 3))}.{listing}");
    }

    #endregion

    #region Operators

    /// <summary>Evaluates a binary operator.</summary>
    public FlyValue EvalBinary(BinaryExpr binary, Env env)
    {
        if (binary.Op == "and")
        {
            FlyValue left = Eval(binary.Left, env);
            return left.IsTruthy() ? Eval(binary.Right, env) : left;
        }
        if (binary.Op == "or")
        {
            FlyValue left = Eval(binary.Left, env);
            return left.IsTruthy() ? left : Eval(binary.Right, env);
        }
        FlyValue a = Eval(binary.Left, env);
        FlyValue b = Eval(binary.Right, env);
        switch (binary.Op)
        {
            case "==":
                return FlyValue.FromBool(ValuesEqual(a, b));
            case "!=":
                return FlyValue.FromBool(!ValuesEqual(a, b));
            case "<":
            case "<=":
            case ">":
            case ">=":
                {
                    int cmp;
                    if (a.IsNumber && b.IsNumber)
                    {
                        cmp = a.AsDouble.CompareTo(b.AsDouble);
                    }
                    else if (a.Kind == ValueKind.String && b.Kind == ValueKind.String)
                    {
                        cmp = string.CompareOrdinal(a.StringValue, b.StringValue);
                    }
                    else
                    {
                        return FlyValue.False;
                    }
                    return FlyValue.FromBool(binary.Op switch { "<" => cmp < 0, "<=" => cmp <= 0, ">" => cmp > 0, _ => cmp >= 0 });
                }
            case "~":
                if (a.IsGraphRef || b.IsGraphRef || a.Kind == ValueKind.Null || b.Kind == ValueKind.Null)
                {
                    return FlyValue.False;
                }
                return FlyValue.FromBool(a.ToDisplay().Contains(b.ToDisplay(), StringComparison.OrdinalIgnoreCase));
            case "~=":
                if (a.IsGraphRef || a.Kind == ValueKind.Null)
                {
                    return FlyValue.False;
                }
                try
                {
                    return FlyValue.FromBool(Regex.IsMatch(a.ToDisplay(), b.ToDisplay(), RegexOptions.None, TimeSpan.FromSeconds(1)));
                }
                catch (ArgumentException ex)
                {
                    throw new FlyPatchException($"invalid regex '{b.ToDisplay()}': {ex.Message}");
                }
            case "+":
                if (a.Kind == ValueKind.String || b.Kind == ValueKind.String)
                {
                    CountBuilt(a.Size + b.Size);
                    return FlyValue.FromString(a.ToDisplay() + b.ToDisplay());
                }
                if (a.Kind == ValueKind.List && b.Kind == ValueKind.List)
                {
                    CountBuilt(a.Size + b.Size);
                    return FlyValue.FromList([.. a.ListValue, .. b.ListValue]);
                }
                return Arithmetic(a, b, "+");
            case "-":
            case "*":
            case "/":
            case "//":
            case "%":
                return Arithmetic(a, b, binary.Op);
        }
        throw new FlyPatchException($"unknown operator '{binary.Op}'");
    }

    /// <summary>Numeric arithmetic. Int op Int stays Int, except '/'.</summary>
    public static FlyValue Arithmetic(FlyValue a, FlyValue b, string op)
    {
        if (!a.IsNumber || !b.IsNumber)
        {
            throw new FlyPatchException($"can't use '{op}' on a {a.TypeName} and a {b.TypeName}");
        }
        if ((op == "/" || op == "//" || op == "%") && b.AsDouble == 0)
        {
            throw new FlyPatchException("division by zero");
        }
        if (a.Kind == ValueKind.Int && b.Kind == ValueKind.Int && op != "/")
        {
            long x = a.IntValue, y = b.IntValue;
            return FlyValue.FromInt(op switch
            {
                "+" => x + y,
                "-" => x - y,
                "*" => x * y,
                "//" => (long)Math.Floor((double)x / y),
                _ => ((x % y) + y) % y
            });
        }
        double da = a.AsDouble, db = b.AsDouble;
        return op switch
        {
            "+" => FlyValue.FromFloat(da + db),
            "-" => FlyValue.FromFloat(da - db),
            "*" => FlyValue.FromFloat(da * db),
            "/" => FlyValue.FromFloat(da / db),
            "//" => FlyValue.FromFloat(Math.Floor(da / db)),
            _ => FlyValue.FromFloat(da - (db * Math.Floor(da / db)))
        };
    }

    /// <summary>Equality used by '==' and '!='.</summary>
    public static bool ValuesEqual(FlyValue a, FlyValue b)
    {
        if (a.IsNumber && b.IsNumber)
        {
            return a.AsDouble == b.AsDouble;
        }
        if (a.Kind != b.Kind)
        {
            return false;
        }
        return a.Kind switch
        {
            ValueKind.Null => true,
            ValueKind.Bool => a.BoolValue == b.BoolValue,
            ValueKind.String => a.StringValue == b.StringValue,
            ValueKind.Output => a.NodeId == b.NodeId && a.OutputIndex == b.OutputIndex,
            ValueKind.Node => a.NodeId == b.NodeId,
            ValueKind.NodeSet => a.NodeIds.SequenceEqual(b.NodeIds),
            ValueKind.List => a.ListValue.Count == b.ListValue.Count && a.ListValue.Zip(b.ListValue).All(p => ValuesEqual(p.First, p.Second)),
            ValueKind.Object => a.ObjectEntries.Count == b.ObjectEntries.Count && a.ObjectEntries.All(e => b.ObjectLookup(e.Key) is FlyValue other && ValuesEqual(e.Value, other)),
            _ => ReferenceEquals(a, b)
        };
    }

    #endregion

    #region Builtins and functions

    /// <summary>Gets a '$name' built-in (or a splice's '$in'/'$prev').</summary>
    public FlyValue GetBuiltin(string name, Env env)
    {
        if (env.TryGet($"${name}", out FlyValue local))
        {
            return local;
        }
        T2IParamInput input = G.UserInput;
        switch (name)
        {
            case "seed":
                return FlyValue.FromInt(input.Get(T2IParamTypes.Seed, -1));
            case "steps":
                return FlyValue.FromInt(input.Get(T2IParamTypes.Steps, 20));
            case "cfg":
                return FlyValue.FromFloat(input.Get(T2IParamTypes.CFGScale, 7));
            case "width":
                return FlyValue.FromInt(input.GetImageWidth());
            case "height":
                return FlyValue.FromInt(input.GetImageHeight());
            case "prompt":
                return FlyValue.FromString(input.Get(T2IParamTypes.Prompt, ""));
            case "negative":
                return FlyValue.FromString(input.Get(T2IParamTypes.NegativePrompt, ""));
            case "features":
                return FlyValue.FromList([.. G.Features.Order().Select(FlyValue.FromString)]);
            case "model":
                {
                    T2IModel model = input.Get(T2IParamTypes.Model, null);
                    return FlyValue.FromMap("model", key => key switch
                    {
                        "name" => FlyValue.FromString(model?.Name),
                        "class" => FlyValue.FromString(model?.ModelClass?.ID),
                        "compat" => FlyValue.FromString(model?.ModelClass?.CompatClass?.ID),
                        _ => null
                    });
                }
            case "load":
                return FlyValue.FromMap("load", key => key switch
                {
                    "type" => CurrentHook == HookKind.EveryModel ? FlyValue.FromString(G.LoadingModelType) : FlyValue.Null,
                    _ => null
                });
            case "param":
                return FlyValue.FromMap("param", GetParam);
            case "in":
            case "prev":
                throw new FlyPatchException($"'${name}' is only available inside a 'splice' block");
        }
        throw new FlyPatchException($"unknown built-in '${name}'. Built-ins: $seed, $steps, $cfg, $width, $height, $prompt, $negative, $model.name, $model.class, $model.compat, $load.type, $param.<id>, $features");
    }

    /// <summary>Looks up any Swarm parameter by ID, for '$param.id'.</summary>
    public FlyValue GetParam(string key)
    {
        if (!T2IParamTypes.TryGetType(T2IParamTypes.CleanTypeName(key), out T2IParamType type, G.UserInput))
        {
            throw new FlyPatchException($"unknown Swarm parameter '{key}' in '$param.{key}'");
        }
        if (!G.UserInput.TryGetRaw(type, out object raw) || raw is null)
        {
            return FlyValue.Null;
        }
        return raw switch
        {
            bool b => FlyValue.FromBool(b),
            int i => FlyValue.FromInt(i),
            long l => FlyValue.FromInt(l),
            float f => FlyValue.FromFloat(f),
            double d => FlyValue.FromFloat(d),
            string s => FlyValue.FromString(s),
            T2IModel m => FlyValue.FromString(m.Name),
            IEnumerable<string> list => FlyValue.FromList([.. list.Select(FlyValue.FromString)]),
            _ => FlyValue.FromString(raw.ToString())
        };
    }

    /// <summary>Evaluates a built-in function call.</summary>
    public FlyValue CallFunction(CallExpr call, Env env)
    {
        string fn = call.Function;
        if (fn == "exists" || fn == "count")
        {
            if (call.Args.Count != 1)
            {
                throw new FlyPatchException($"{fn}() takes one selector");
            }
            List<string> ids = EvalNodeIds(call.Args[0], env, true);
            return fn == "exists" ? FlyValue.FromBool(ids.Count > 0) : FlyValue.FromInt(ids.Count);
        }
        if (fn == "model" || fn == "has_model")
        {
            return CallModel(call, env, fn == "has_model");
        }
        if (call.Named.Count > 0)
        {
            throw new FlyPatchException($"{fn}() doesn't take a named argument '{call.Named.Keys.First()}'");
        }
        List<FlyValue> args = [.. call.Args.Select(a => Eval(a, env))];
        FlyValue Arg(int index)
        {
            if (index >= args.Count)
            {
                throw new FlyPatchException($"{fn}() needs at least {index + 1} argument(s)");
            }
            return args[index];
        }
        double Num(FlyValue v)
        {
            if (!v.IsNumber)
            {
                throw new FlyPatchException($"{fn}() needs a number, got a {v.TypeName}");
            }
            return v.AsDouble;
        }
        switch (fn)
        {
            case "min":
            case "max":
                {
                    if (args.Count == 0)
                    {
                        throw new FlyPatchException($"{fn}() needs at least one argument");
                    }
                    FlyValue best = args[0];
                    Num(best);
                    foreach (FlyValue v in args.Skip(1))
                    {
                        double d = Num(v);
                        if (fn == "min" ? d < best.AsDouble : d > best.AsDouble)
                        {
                            best = v;
                        }
                    }
                    return best;
                }
            case "round":
                {
                    double x = Num(Arg(0));
                    if (args.Count > 1)
                    {
                        return FlyValue.FromFloat(Math.Round(x, (int)Num(args[1]), MidpointRounding.AwayFromZero));
                    }
                    return FlyValue.FromInt((long)Math.Round(x, MidpointRounding.AwayFromZero));
                }
            case "floor":
                return FlyValue.FromInt((long)Math.Floor(Num(Arg(0))));
            case "ceil":
                return FlyValue.FromInt((long)Math.Ceiling(Num(Arg(0))));
            case "abs":
                {
                    FlyValue v = Arg(0);
                    Num(v);
                    return v.Kind == ValueKind.Int ? FlyValue.FromInt(Math.Abs(v.IntValue)) : FlyValue.FromFloat(Math.Abs(v.FloatValue));
                }
            case "int":
                {
                    FlyValue v = Arg(0);
                    if (v.IsNumber)
                    {
                        return FlyValue.FromInt((long)Math.Truncate(v.AsDouble));
                    }
                    if (v.Kind == ValueKind.Bool)
                    {
                        return FlyValue.FromInt(v.BoolValue ? 1 : 0);
                    }
                    if (v.Kind == ValueKind.String && double.TryParse(v.StringValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                    {
                        return FlyValue.FromInt((long)Math.Truncate(parsed));
                    }
                    throw new FlyPatchException($"int() can't convert {v.ToDisplay()}");
                }
            case "float":
                {
                    FlyValue v = Arg(0);
                    if (v.IsNumber)
                    {
                        return FlyValue.FromFloat(v.AsDouble);
                    }
                    if (v.Kind == ValueKind.String && double.TryParse(v.StringValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                    {
                        return FlyValue.FromFloat(parsed);
                    }
                    throw new FlyPatchException($"float() can't convert {v.ToDisplay()}");
                }
            case "str":
                CountSize(Arg(0).Size);
                return FlyValue.FromString(Arg(0).ToDisplay());
            case "lower":
                CountSize(Arg(0).Size);
                return FlyValue.FromString(Arg(0).ToDisplay().ToLowerInvariant());
            case "upper":
                CountSize(Arg(0).Size);
                return FlyValue.FromString(Arg(0).ToDisplay().ToUpperInvariant());
            case "has_node":
                {
                    string className = Arg(0).ToDisplay();
                    if (!Info.Available)
                    {
                        Warn($"has_node(\"{className}\"): no ComfyUI node info is available, assuming false");
                        return FlyValue.False;
                    }
                    return FlyValue.FromBool(Info.HasClass(className));
                }
        }
        throw new FlyPatchException($"unknown function '{fn}'");
    }

    /// <summary>Evaluates model(...) or has_model(...).</summary>
    public FlyValue CallModel(CallExpr call, Env env, bool check)
    {
        string fn = call.Function;
        if (call.Args.Count != 1)
        {
            throw new FlyPatchException($"{fn}() takes one model name or a list of them, plus optional folder:, any: and from:");
        }
        FlyValue nameValue = Eval(call.Args[0], env);
        List<string> queries = nameValue.Kind == ValueKind.List ? [.. nameValue.ListValue.Select(v => v.ToDisplay())] : [nameValue.ToDisplay()];
        if (queries.Count == 0)
        {
            throw new FlyPatchException($"{fn}() needs at least one model name in its list");
        }
        string folder = null;
        string from = null;
        bool any = false;
        foreach ((string key, Expr valueExpr) in call.Named)
        {
            FlyValue value = Eval(valueExpr, env);
            if (key == "folder")
            {
                folder = value.ToDisplay();
            }
            else if (key == "any")
            {
                any = value.IsTruthy();
            }
            else if (key == "from")
            {
                from = value.ToDisplay();
            }
            else
            {
                throw new FlyPatchException($"{fn}() doesn't take a named argument '{key}' (use folder:, any: or from:)");
            }
        }
        try
        {
            return FlyValue.FromString(ResolveModel(queries, folder, any));
        }
        catch (FlyPatchException) when (check)
        {
            return FlyValue.False;
        }
        catch (FlyPatchException ex) when (!string.IsNullOrWhiteSpace(from))
        {
            throw new FlyPatchException($"{ex.Message}. You can get it from {from}");
        }
    }

    /// <summary>
    /// Resolves model queries (a priority list, see <see cref="ModelResolver.ResolveFirst"/>) using the current input context's dropdown list, falling back
    /// to the folder listing. Models the user's role doesn't allow are never found or named.
    /// </summary>
    public string ResolveModel(List<string> queries, string folder, bool any)
    {
        Session session = G.UserInput?.SourceSession;
        string separator = G.ModelFolderFormat ?? $"{Path.DirectorySeparatorChar}";
        InputDef inputDef = ContextClass is null ? null : Info.Get(ContextClass)?.Inputs.GetValueOrDefault(ContextInput);
        if (inputDef?.Options is not null && inputDef.Options.Count > 0)
        {
            try
            {
                return ModelResolver.ResolveFirst(queries, ModelResolver.AllowedFor(session, inputDef.Options), any, $"the '{ContextInput}' list of {ContextClass}");
            }
            catch (FlyPatchException) when (folder is not null)
            {
                return ModelResolver.ResolveFirst(queries, ModelResolver.ListFolder(folder, separator, session), any, $"model folder '{folder}'");
            }
        }
        if (folder is not null)
        {
            return ModelResolver.ResolveFirst(queries, ModelResolver.ListFolder(folder, separator, session), any, $"model folder '{folder}'");
        }
        string described = ModelResolver.Describe(queries);
        if (ContextClass is not null && inputDef is not null)
        {
            throw new FlyPatchException($"{described}: input '{ContextInput}' of {ContextClass} isn't a model dropdown, so pass folder: \"...\" (eg folder: \"loras\")");
        }
        throw new FlyPatchException($"{described} is not the value of a node's model input here, so pass folder: \"...\" (eg folder: \"upscale_models\")");
    }

    #endregion
}
