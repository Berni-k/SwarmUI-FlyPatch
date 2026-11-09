using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using FlyPatch.Lang;
using FlyPatch.Runtime;
using FreneticUtilities.FreneticExtensions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FlyPatch.Diff;

/// <summary>
/// Matches an edited workflow (eg changed in ComfyUI) against the workflow Swarm generated, and writes FlyPatch statements that turn the original into the edited one.
/// Selectors are written for the finished workflow that was compared; see <see cref="Compose"/> for where the statements can run.
/// </summary>
public class WorkflowDiff
{
    /// <summary>The workflow Swarm generated (API format).</summary>
    public JObject Original;

    /// <summary>The edited workflow (API format).</summary>
    public JObject Edited;

    /// <summary>Node definitions, for output names (may be empty).</summary>
    public ObjectInfo Info;

    /// <summary>Returns the Swarm parameter an original input value comes from (original node ID, input name, original value), or null. Such changes are offered separately, not applied by default.</summary>
    public Func<string, string, JToken, string> ParamOf = (_, _, _) => null;

    /// <summary>Names that generated variables must not use (eg names already in the user's script).</summary>
    public HashSet<string> TakenNames = [];

    /// <summary>Edited node ID to its matched original node ID.</summary>
    public Dictionary<string, string> EditToOrig = [];

    /// <summary>Original node ID to its matched edited node ID.</summary>
    public Dictionary<string, string> OrigToEdit = [];

    /// <summary>How many nodes matched by having the same ID and class.</summary>
    public int MatchedById;

    /// <summary>How many nodes matched by class and links (IDs differed).</summary>
    public int MatchedByStructure;

    /// <summary>Edited nodes with no original counterpart, in node order.</summary>
    public List<string> NewNodes = [];

    /// <summary>Original nodes missing from the edited workflow, in node order.</summary>
    public List<string> RemovedNodes = [];

    /// <summary>Generated statements, in order. A statement may span several lines.</summary>
    public List<string> Statements = [];

    /// <summary>Changes to values that come from Swarm parameters, not included in <see cref="Statements"/>: {node, input, param, from, to, code}.</summary>
    public List<JObject> ParamChanges = [];

    /// <summary>Things that couldn't be expressed exactly.</summary>
    public List<string> Notes = [];

    /// <summary>Words that can't be used as variable names, or that would be read as statements.</summary>
    public static readonly HashSet<string> Keywords = ["on", "set", "reroute", "splice", "remove", "bypass", "save", "if", "elif", "else", "for", "require", "log", "fail", "after", "before", "as", "first", "last", "new", "has", "from", "to", "node", "id"];

    /// <summary>Statement lines longer than this are split, one input per line.</summary>
    public const int MaxLineLength = 110;

    #region Helpers

    /// <summary>True if a value is a link [id, index] to a node in the workflow.</summary>
    public static bool IsLink(JToken value, JObject workflow)
    {
        return value is JArray arr && arr.Count == 2 && (arr[0].Type == JTokenType.String || arr[0].Type == JTokenType.Integer) && arr[1].Type == JTokenType.Integer && workflow.ContainsKey($"{arr[0]}");
    }

    /// <summary>The class of a node.</summary>
    public static string ClassOf(JObject workflow, string id)
    {
        return $"{workflow[id]?["class_type"]}";
    }

    /// <summary>The inputs object of a node (empty if missing).</summary>
    public static JObject InputsOf(JObject workflow, string id)
    {
        return workflow[id]?["inputs"] as JObject ?? [];
    }

    /// <summary>Sort key for FlyPatch's node order: Swarm's fixed IDs (below 100), then dynamic IDs, then anything else.</summary>
    public static (int, long, string) OrderKey(string id)
    {
        if (long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out long num))
        {
            return (num < 100 ? 0 : 1, num, id);
        }
        return (2, 0, id);
    }

    /// <summary>Node IDs of a workflow in node order.</summary>
    public static List<string> Ordered(IEnumerable<string> ids)
    {
        return [.. ids.OrderBy(OrderKey)];
    }

    /// <summary>True for a plain identifier that isn't a keyword.</summary>
    public static bool IsPlainName(string text)
    {
        return Regex.IsMatch(text, "^[A-Za-z_][A-Za-z0-9_]*$") && !Keywords.Contains(text) && !Parser.Reserved.Contains(text) && !Parser.Functions.Contains(text);
    }

    /// <summary>A class name as written in a script, quoted if needed.</summary>
    public static string ClassText(string className)
    {
        return IsPlainName(className) ? className : Quote(className);
    }

    /// <summary>An input name as written after '.' or before ':', quoted if it isn't an identifier (or is 'in'/'out', which pick inputs/outputs after a '.').</summary>
    public static string MemberText(string name)
    {
        return Regex.IsMatch(name, "^[A-Za-z_][A-Za-z0-9_]*$") && name != "in" && name != "out" ? name : Quote(name);
    }

    /// <summary>A double-quoted string literal.</summary>
    public static string Quote(string text)
    {
        StringBuilder sb = new("\"");
        foreach (char c in text.Replace("\r\n", "\n"))
        {
            sb.Append(c switch
            {
                '\\' => "\\\\",
                '"' => "\\\"",
                '\n' => "\\n",
                '\t' => "\\t",
                '\r' => "\\n",
                _ => $"{c}"
            });
        }
        return sb.Append('"').ToString();
    }

    /// <summary>Writes a JSON value as a FlyPatch literal (null if it can't be written).</summary>
    public static string Literal(JToken value)
    {
        switch (value?.Type)
        {
            case null:
            case JTokenType.Null:
                return "null";
            case JTokenType.String:
                {
                    string text = $"{value}".Replace("\r\n", "\n");
                    // Multi-line text reads better raw, when that's safe.
                    if (text.Contains('\n') && !text.Contains("\"\"\"") && !text.EndsWith('"') && !text.Contains('\r'))
                    {
                        return $"\"\"\"{(text.StartsWith('\n') ? "\n" : "")}{text}\"\"\"";
                    }
                    return Quote(text);
                }
            case JTokenType.Integer:
                return value.ToString(Formatting.None);
            case JTokenType.Float:
                {
                    string text = value.ToString(Formatting.None);
                    return text.Contains('.') || text.Contains('E') || text.Contains('e') ? text : text + ".0";
                }
            case JTokenType.Boolean:
                return value.Value<bool>() ? "true" : "false";
            case JTokenType.Array:
                {
                    List<string> items = [];
                    foreach (JToken item in (JArray)value)
                    {
                        string literal = Literal(item);
                        if (literal is null)
                        {
                            return null;
                        }
                        items.Add(literal);
                    }
                    return $"[{string.Join(", ", items)}]";
                }
            default:
                return null;
        }
    }

    /// <summary>A variable name for a node class (snake_case, eg CLIPTextEncode becomes clip_text_encode), unique against <see cref="TakenNames"/>.</summary>
    public string UniqueName(string className)
    {
        string spaced = Regex.Replace(Regex.Replace(className, "([a-z0-9])([A-Z])", "$1 $2"), "([A-Z])([A-Z][a-z])", "$1 $2");
        string name = string.Join("_", Regex.Split(spaced, "[^A-Za-z0-9]+").Where(w => w.Length > 0).Select(w => w.ToLowerInvariant()));
        if (name.Length == 0)
        {
            name = "node";
        }
        if (char.IsDigit(name[0]))
        {
            name = "n" + name;
        }
        if (name.Length > 24)
        {
            name = name[..24].TrimEnd('_');
        }
        string result = name;
        for (int i = 2; TakenNames.Contains(result) || !IsPlainName(result); i++)
        {
            result = $"{name}{i}";
        }
        TakenNames.Add(result);
        return result;
    }

    /// <summary>Consumers of each output: "id:index" to the (node, input) pairs that link to it.</summary>
    public static Dictionary<string, List<(string Node, string Input)>> Consumers(JObject workflow)
    {
        Dictionary<string, List<(string, string)>> result = [];
        foreach (JProperty node in workflow.Properties())
        {
            foreach (JProperty input in InputsOf(workflow, node.Name).Properties())
            {
                if (IsLink(input.Value, workflow))
                {
                    string key = $"{input.Value[0]}:{input.Value[1]}";
                    if (!result.TryGetValue(key, out List<(string, string)> list))
                    {
                        list = [];
                        result[key] = list;
                    }
                    list.Add((node.Name, input.Name));
                }
            }
        }
        return result;
    }

    #endregion

    #region Matching

    /// <summary>Pairs up nodes: same ID and class first, then by class and how they're linked to already-matched nodes.</summary>
    public void Match()
    {
        foreach (JProperty node in Edited.Properties())
        {
            if (Original[node.Name] is JObject && ClassOf(Original, node.Name) == ClassOf(Edited, node.Name))
            {
                Pair(node.Name, node.Name);
                MatchedById++;
            }
        }
        Dictionary<string, List<(string, string)>> origConsumers = Consumers(Original);
        for (int round = 0; round < 20; round++)
        {
            List<string> freeEdited = [.. Ordered(Edited.Properties().Select(p => p.Name).Where(id => !EditToOrig.ContainsKey(id)))];
            List<string> freeOrig = [.. Ordered(Original.Properties().Select(p => p.Name).Where(id => !OrigToEdit.ContainsKey(id)))];
            List<(int Score, string Edit, string Orig)> candidates = [];
            foreach (string e in freeEdited)
            {
                string className = ClassOf(Edited, e);
                List<string> sameClass = [.. freeOrig.Where(o => ClassOf(Original, o) == className)];
                bool onlyPair = sameClass.Count == 1 && freeEdited.Count(x => ClassOf(Edited, x) == className) == 1;
                foreach (string o in sameClass)
                {
                    int score = Score(e, o, origConsumers);
                    if (score > 0 || onlyPair)
                    {
                        candidates.Add((score, e, o));
                    }
                }
            }
            bool any = false;
            foreach ((int _, string e, string o) in candidates.OrderByDescending(c => c.Score).ThenBy(c => OrderKey(c.Orig)))
            {
                if (!EditToOrig.ContainsKey(e) && !OrigToEdit.ContainsKey(o))
                {
                    Pair(e, o);
                    MatchedByStructure++;
                    any = true;
                }
            }
            if (!any)
            {
                break;
            }
        }
        NewNodes = Ordered(Edited.Properties().Select(p => p.Name).Where(id => !EditToOrig.ContainsKey(id)));
        RemovedNodes = Ordered(Original.Properties().Select(p => p.Name).Where(id => !OrigToEdit.ContainsKey(id)));
    }

    /// <summary>Records a matched pair.</summary>
    public void Pair(string edit, string orig)
    {
        EditToOrig[edit] = orig;
        OrigToEdit[orig] = edit;
    }

    /// <summary>How alike an unmatched edited node and an unmatched original node of the same class are: links from and to matched nodes, and equal values.</summary>
    public int Score(string e, string o, Dictionary<string, List<(string Node, string Input)>> origConsumers)
    {
        int score = 0;
        JObject editInputs = InputsOf(Edited, e);
        JObject origInputs = InputsOf(Original, o);
        foreach (JProperty input in editInputs.Properties())
        {
            JToken origValue = origInputs[input.Name];
            if (origValue is null)
            {
                continue;
            }
            if (IsLink(input.Value, Edited) && IsLink(origValue, Original))
            {
                if (EditToOrig.TryGetValue($"{input.Value[0]}", out string mapped) && mapped == $"{origValue[0]}" && input.Value[1].Value<int>() == origValue[1].Value<int>())
                {
                    score += 3;
                }
            }
            else if (JToken.DeepEquals(input.Value, origValue))
            {
                score += 1;
            }
        }
        foreach ((string key, List<(string Node, string Input)> users) in origConsumers)
        {
            if (!key.StartsWith(o + ":"))
            {
                continue;
            }
            foreach ((string user, string input) in users)
            {
                if (OrigToEdit.TryGetValue(user, out string editUser) && InputsOf(Edited, editUser)[input] is JArray link && IsLink(link, Edited) && $"{link[0]}" == e)
                {
                    score += 3;
                }
            }
        }
        return score;
    }

    #endregion

    #region Generating

    /// <summary>A node in the simulated workflow while statements are generated (to write selectors that are right at that point of the script).</summary>
    public record class SimNode(string Id, string Class, bool IsNew);

    /// <summary>The simulated workflow: original nodes not yet removed, then created nodes (edited IDs), in node order.</summary>
    public List<SimNode> Current = [];

    /// <summary>Variable names of created nodes, by edited node ID.</summary>
    public Dictionary<string, string> NewNames = [];

    /// <summary>Edited (node, input) pairs whose link change is already done by a splice or bypass.</summary>
    public HashSet<(string, string)> Handled = [];

    /// <summary>A selector for an original node that finds exactly it at this point of the script.</summary>
    public string Sel(string origId)
    {
        SimNode self = Current.First(n => n.Id == origId && !n.IsNew);
        List<SimNode> sameClass = [.. Current.Where(n => n.Class == self.Class)];
        bool mixed = sameClass.Any(n => n.IsNew);
        List<SimNode> candidates = [.. sameClass.Where(n => !n.IsNew)];
        string selector = ClassText(self.Class) + (mixed ? "(not new)" : "");
        if (candidates.Count > 1)
        {
            int position = candidates.IndexOf(self);
            selector += position == 0 ? "[first]" : (position == candidates.Count - 1 ? "[last]" : $"[{position}]");
        }
        return selector;
    }

    /// <summary>The '.member' for an output: its name when that's unambiguous, otherwise its index.</summary>
    public string OutputMember(string className, int index)
    {
        NodeDef def = Info?.Get(className);
        if (def is not null && index < def.OutputNames.Count)
        {
            string name = def.OutputNames[index];
            bool unique = def.OutputNames.Count(n => n == name) == 1 && !def.Inputs.ContainsKey(name);
            if (unique && IsPlainName(name))
            {
                return name;
            }
        }
        return $"{index}";
    }

    /// <summary>A script reference to an edited node's output: a created node's name or a selector for its original, plus the output.</summary>
    public string Ref(string editId, int index)
    {
        string className = ClassOf(Edited, editId);
        string target = NewNames.TryGetValue(editId, out string name) ? name : Sel(EditToOrig[editId]);
        return $"{target}.{OutputMember(className, index)}";
    }

    /// <summary>The script text for an edited input value: a literal, or a reference for a link.</summary>
    public string ValueText(JToken value, string spliceIn = null, string splicePrev = null)
    {
        if (IsLink(value, Edited))
        {
            string key = $"{value[0]}:{value[1]}";
            if (spliceIn is not null && key == spliceIn)
            {
                return "$in";
            }
            if (splicePrev is not null && key == splicePrev)
            {
                return "$prev";
            }
            return Ref($"{value[0]}", value[1].Value<int>());
        }
        return Literal(value);
    }

    /// <summary>Writes '{ a: 1, b: 2 }' after a prefix, on one line or (when long) one input per line.</summary>
    public static string FieldBlock(string prefix, List<string> fields, string indent = "")
    {
        string oneLine = $"{prefix} {{ {string.Join(", ", fields)} }}";
        if (indent.Length + oneLine.Length <= MaxLineLength)
        {
            return oneLine;
        }
        return $"{prefix} {{\n{string.Join("\n", fields.Select(f => $"{indent}    {f},"))}\n{indent}}}";
    }

    /// <summary>The fields of a node literal for a created node.</summary>
    public List<string> NodeFields(string editId, string spliceIn = null, string splicePrev = null)
    {
        List<string> fields = [];
        foreach (JProperty input in InputsOf(Edited, editId).Properties())
        {
            if (Present(input.Value) is null)
            {
                continue;
            }
            string text = ValueText(input.Value, spliceIn, splicePrev);
            if (text is null)
            {
                Notes.Add($"#{editId} ({ClassOf(Edited, editId)}).{input.Name}: this kind of value can't be written in a script, so it was left out");
                continue;
            }
            fields.Add($"{MemberText(input.Name)}: {text}");
        }
        return fields;
    }

    /// <summary>A created node becomes a statement unit: either one named node, or a splice chain.</summary>
    public class Unit
    {
        /// <summary>Edited IDs of the created nodes, in chain order.</summary>
        public List<string> Nodes = [];

        /// <summary>For a splice: the original output "origId:index" it goes after (or whose consumer input it goes before).</summary>
        public string SpliceSource;

        /// <summary>For a splice before one input: the original (node, input); null for a splice after an output.</summary>
        public (string Node, string Input)? BeforeInput;

        /// <summary>For a splice: the input (by edited node and name) that takes $in on the first node.</summary>
        public string FirstInput;
    }

    /// <summary>Generates <see cref="Statements"/> and <see cref="ParamChanges"/> (call <see cref="Match"/> first).</summary>
    public void Generate()
    {
        Current = [.. Ordered(Original.Properties().Select(p => p.Name)).Select(id => new SimNode(id, ClassOf(Original, id), false))];
        Dictionary<string, List<(string Node, string Input)>> origConsumers = Consumers(Original);
        Dictionary<string, List<(string Node, string Input)>> editConsumers = Consumers(Edited);
        List<(string Node, string Input)> consumersOf(Dictionary<string, List<(string, string)>> map, string id, int index) => map.TryGetValue($"{id}:{index}", out List<(string, string)> list) ? list : [];
        HashSet<string> newSet = [.. NewNodes];
        // 1. Bypasses: a removed node whose users now take what fed one of its inputs.
        Dictionary<string, string> bypassVia = [];
        foreach (string removed in RemovedNodes)
        {
            List<(string Node, string Input)> users = [.. origConsumers.Where(p => p.Key.StartsWith(removed + ":")).SelectMany(p => p.Value).Where(u => OrigToEdit.ContainsKey(u.Node))];
            if (users.Count == 0)
            {
                continue;
            }
            foreach (JProperty input in InputsOf(Original, removed).Properties())
            {
                if (!IsLink(input.Value, Original) || !OrigToEdit.TryGetValue($"{input.Value[0]}", out string feedEdit))
                {
                    continue;
                }
                int feedIndex = input.Value[1].Value<int>();
                bool all = users.All(u => InputsOf(Edited, OrigToEdit[u.Node])[u.Input] is JToken now && IsLink(now, Edited) && $"{now[0]}" == feedEdit && now[1].Value<int>() == feedIndex);
                if (all)
                {
                    bypassVia[removed] = input.Name;
                    foreach ((string user, string userInput) in users)
                    {
                        Handled.Add((OrigToEdit[user], userInput));
                    }
                    break;
                }
            }
        }
        // 2. Splices: a chain of new nodes put on an existing link.
        List<Unit> units = [];
        HashSet<string> inUnit = [];
        foreach (string start in NewNodes)
        {
            if (inUnit.Contains(start))
            {
                continue;
            }
            Unit splice = TrySplice(start, newSet, inUnit, origConsumers, editConsumers);
            if (splice is not null)
            {
                units.Add(splice);
                inUnit.UnionWith(splice.Nodes);
            }
        }
        foreach (string id in NewNodes)
        {
            if (!inUnit.Contains(id))
            {
                units.Add(new Unit() { Nodes = [id] });
                inUnit.Add(id);
            }
        }
        // Created nodes come first, each after the created nodes it links to.
        Dictionary<string, Unit> unitOf = [];
        foreach (Unit unit in units)
        {
            foreach (string id in unit.Nodes)
            {
                unitOf[id] = unit;
            }
        }
        List<Unit> emitted = [];
        HashSet<Unit> done = [];
        void emitUnit(Unit unit, HashSet<Unit> visiting)
        {
            if (done.Contains(unit) || !visiting.Add(unit))
            {
                return;
            }
            foreach (string id in unit.Nodes)
            {
                foreach (JProperty input in InputsOf(Edited, id).Properties())
                {
                    if (IsLink(input.Value, Edited) && unitOf.TryGetValue($"{input.Value[0]}", out Unit dependency) && dependency != unit)
                    {
                        emitUnit(dependency, visiting);
                    }
                }
            }
            done.Add(unit);
            emitted.Add(unit);
        }
        foreach (Unit unit in units)
        {
            emitUnit(unit, []);
        }
        foreach (Unit unit in emitted)
        {
            EmitUnit(unit);
        }
        // 3. Reroutes: every user of an original output moved to the same new output.
        HashSet<string> newIds = [.. NewNodes];
        foreach ((string key, List<(string Node, string Input)> users) in origConsumers)
        {
            string source = key.BeforeLast(':');
            if (!OrigToEdit.ContainsKey(source))
            {
                continue;
            }
            List<(string Node, string Input)> live = [.. users.Where(u => OrigToEdit.ContainsKey(u.Node) && !Handled.Contains((OrigToEdit[u.Node], u.Input)))];
            if (live.Count < 2)
            {
                continue;
            }
            JToken first = InputsOf(Edited, OrigToEdit[live[0].Node])[live[0].Input];
            if (!IsLink(first, Edited) || !newIds.Contains($"{first[0]}"))
            {
                continue;
            }
            bool same = live.All(u => InputsOf(Edited, OrigToEdit[u.Node])[u.Input] is JToken v && JToken.DeepEquals(v, first));
            // Reroute moves every user of the old output, so it only fits if no other created node still uses it (except upstream of the new output).
            HashSet<string> upstream = Upstream(Edited, $"{first[0]}");
            string editSource = OrigToEdit[source];
            int sourceIndex = int.Parse(key.AfterLast(':'));
            bool otherUsers = consumersOf(editConsumers, editSource, sourceIndex).Any(u => newIds.Contains(u.Node) && !upstream.Contains(u.Node));
            if (same && !otherUsers)
            {
                Statements.Add($"reroute {Sel(source)}.{OutputMember(ClassOf(Original, source), sourceIndex)} -> {Ref($"{first[0]}", first[1].Value<int>())}");
                foreach ((string user, string userInput) in live)
                {
                    Handled.Add((OrigToEdit[user], userInput));
                }
            }
        }
        // 4. Input changes on matched nodes.
        foreach (string orig in Ordered(OrigToEdit.Keys))
        {
            string edit = OrigToEdit[orig];
            JObject origInputs = InputsOf(Original, orig);
            JObject editInputs = InputsOf(Edited, edit);
            List<string> fields = [];
            List<string> names = [.. origInputs.Properties().Select(p => p.Name)];
            names.AddRange(editInputs.Properties().Select(p => p.Name).Where(n => !origInputs.ContainsKey(n)));
            foreach (string name in names)
            {
                if (Handled.Contains((edit, name)))
                {
                    continue;
                }
                JToken was = Present(origInputs[name]);
                JToken now = Present(editInputs[name]);
                if (SameValue(was, now))
                {
                    continue;
                }
                string text = now is null ? "null" : ValueText(now);
                if (text is null)
                {
                    Notes.Add($"{Sel(orig)}.{name}: this kind of value can't be written in a script, so it was left out");
                    continue;
                }
                string param = was is not null && !IsLink(was, Original) && now is not null && !IsLink(now, Edited) ? ParamOf(orig, name, was) : null;
                if (param is not null)
                {
                    ParamChanges.Add(new JObject() { ["orig"] = orig, ["input"] = name, ["param"] = param, ["from"] = Short(was), ["to"] = Short(now), ["text"] = text });
                    continue;
                }
                fields.Add($"{MemberText(name)}: {text}");
            }
            if (fields.Count == 1)
            {
                int colon = fields[0].IndexOf(": ", StringComparison.Ordinal);
                Statements.Add($"{Sel(orig)}.{fields[0][..colon]} = {fields[0][(colon + 2)..]}");
            }
            else if (fields.Count > 1)
            {
                Statements.Add(FieldBlock($"set {Sel(orig)}", fields));
            }
        }
        // 5. Bypasses and removals, users before what they use (so nothing still links to a removed node).
        foreach (string removed in RemovedNodes.OrderByDescending(id => Depth(Original, id)).ThenByDescending(OrderKey))
        {
            Statements.Add(bypassVia.TryGetValue(removed, out string via) ? $"bypass {Sel(removed)}.{MemberText(via)}" : $"remove {Sel(removed)}");
            Current.RemoveAll(n => n.Id == removed && !n.IsNew);
        }
        // Swarm-parameter changes are written for the end of the script (selectors as of then).
        foreach (JObject change in ParamChanges)
        {
            change["code"] = $"{Sel($"{change["orig"]}")}.{MemberText($"{change["input"]}")} = {change["text"]}";
            change["node"] = ClassOf(Original, $"{change["orig"]}");
            change.Remove("text");
            change.Remove("orig");
        }
    }

    /// <summary>A short display form of a value, for reports.</summary>
    public static string Short(JToken value)
    {
        string text = value is null ? "(none)" : value.Type == JTokenType.String ? $"{value}" : value.ToString(Formatting.None);
        text = text.Replace("\n", " ");
        return text.Length > 80 ? text[..77] + "..." : text;
    }

    /// <summary>An input value with JSON null read as missing (Swarm writes some optional inputs as null; ComfyUI drops them when loading a workflow).</summary>
    public static JToken Present(JToken value)
    {
        return value is null || value.Type == JTokenType.Null ? null : value;
    }

    /// <summary>True if an original and an edited input value mean the same (links compared through the node matching; null same as missing).</summary>
    public bool SameValue(JToken was, JToken now)
    {
        was = Present(was);
        now = Present(now);
        if (was is null || now is null)
        {
            return was is null && now is null;
        }
        bool wasLink = IsLink(was, Original);
        bool nowLink = IsLink(now, Edited);
        if (wasLink != nowLink)
        {
            return false;
        }
        if (wasLink)
        {
            return EditToOrig.TryGetValue($"{now[0]}", out string mapped) && mapped == $"{was[0]}" && now[1].Value<int>() == was[1].Value<int>();
        }
        if (was.Type is JTokenType.Integer or JTokenType.Float && now.Type is JTokenType.Integer or JTokenType.Float)
        {
            return was.Value<double>() == now.Value<double>();
        }
        return JToken.DeepEquals(was, now);
    }

    /// <summary>Longest link distance from a node back to a node with no links (for ordering removals).</summary>
    public static int Depth(JObject workflow, string id, Dictionary<string, int> memo = null, int guard = 0)
    {
        memo ??= [];
        if (memo.TryGetValue(id, out int known))
        {
            return known;
        }
        int depth = 0;
        if (guard < 500)
        {
            foreach (JProperty input in InputsOf(workflow, id).Properties())
            {
                if (IsLink(input.Value, workflow))
                {
                    depth = Math.Max(depth, 1 + Depth(workflow, $"{input.Value[0]}", memo, guard + 1));
                }
            }
        }
        memo[id] = depth;
        return depth;
    }

    /// <summary>A node and every node it links from, directly or not.</summary>
    public static HashSet<string> Upstream(JObject workflow, string id)
    {
        HashSet<string> result = [];
        Stack<string> todo = new([id]);
        while (todo.Count > 0)
        {
            string current = todo.Pop();
            if (!result.Add(current))
            {
                continue;
            }
            foreach (JProperty input in InputsOf(workflow, current).Properties())
            {
                if (IsLink(input.Value, workflow))
                {
                    todo.Push($"{input.Value[0]}");
                }
            }
        }
        return result;
    }

    /// <summary>
    /// Tries to read a chain of created nodes starting at <paramref name="start"/> as a splice: the first node takes an original output,
    /// each next node takes the previous one's first output and is its only user, and the last node's first output replaced the original output
    /// for all its users (splice after) or for exactly one input (splice before).
    /// </summary>
    public Unit TrySplice(string start, HashSet<string> newSet, HashSet<string> inUnit, Dictionary<string, List<(string Node, string Input)>> origConsumers, Dictionary<string, List<(string Node, string Input)>> editConsumers)
    {
        List<(string Node, string Input)> usersOf(string id, int index) => editConsumers.TryGetValue($"{id}:{index}", out List<(string, string)> list) ? list : [];
        int allUsers(string id) => editConsumers.Where(p => p.Key.StartsWith(id + ":")).Sum(p => p.Value.Count);
        foreach (JProperty input in InputsOf(Edited, start).Properties())
        {
            if (!IsLink(input.Value, Edited) || !EditToOrig.TryGetValue($"{input.Value[0]}", out string sourceOrig))
            {
                continue;
            }
            int sourceIndex = input.Value[1].Value<int>();
            List<string> chain = [start];
            string current = start;
            while (true)
            {
                List<(string Node, string Input)> next = usersOf(current, 0);
                if (allUsers(current) != 1 || next.Count != 1 || !newSet.Contains(next[0].Node) || inUnit.Contains(next[0].Node) || chain.Contains(next[0].Node))
                {
                    break;
                }
                chain.Add(next[0].Node);
                current = next[0].Node;
            }
            // Shorten the chain until its end replaces the original output.
            while (chain.Count > 0)
            {
                string end = chain[^1];
                List<(string Node, string Input)> endUsers = usersOf(end, 0);
                bool onlyFirstOutput = allUsers(end) == endUsers.Count;
                List<(string Node, string Input)> wereUsers = origConsumers.TryGetValue($"{sourceOrig}:{sourceIndex}", out List<(string Node, string Input)> list) ? [.. list.Where(u => OrigToEdit.ContainsKey(u.Node))] : [];
                bool movedFromSource(string editNode, string editInput) => EditToOrig.TryGetValue(editNode, out string origNode) && InputsOf(Original, origNode)[editInput] is JArray was && IsLink(was, Original) && $"{was[0]}" == sourceOrig && was[1].Value<int>() == sourceIndex;
                if (onlyFirstOutput && endUsers.Count > 0 && endUsers.All(u => movedFromSource(u.Node, u.Input)))
                {
                    Unit unit = new() { Nodes = chain, SpliceSource = $"{sourceOrig}:{sourceIndex}", FirstInput = input.Name };
                    // A splice after the output moves every user, so other created nodes reading it rule that out.
                    string editSource = OrigToEdit[sourceOrig];
                    bool otherNewUsers = usersOf(editSource, sourceIndex).Any(u => newSet.Contains(u.Node) && !chain.Contains(u.Node));
                    if (endUsers.Count == wereUsers.Count && !otherNewUsers)
                    {
                        // Every user moved: splice after the output.
                    }
                    else if (endUsers.Count == 1)
                    {
                        unit.BeforeInput = (EditToOrig[endUsers[0].Node], endUsers[0].Input);
                    }
                    else
                    {
                        break;
                    }
                    foreach ((string user, string userInput) in endUsers)
                    {
                        Handled.Add((user, userInput));
                    }
                    return unit;
                }
                if (chain.Count == 1 || allUsers(chain[^2]) != 1)
                {
                    break;
                }
                chain.RemoveAt(chain.Count - 1);
            }
        }
        return null;
    }

    /// <summary>Writes the statement(s) for a unit of created nodes.</summary>
    public void EmitUnit(Unit unit)
    {
        if (unit.SpliceSource is null)
        {
            string id = unit.Nodes[0];
            string className = ClassOf(Edited, id);
            string name = UniqueName(className);
            NewNames[id] = name;
            Statements.Add(FieldBlock($"{name} = {ClassText(className)}", NodeFields(id)));
            Current.Add(new SimNode(id, className, true));
            return;
        }
        string sourceOrig = unit.SpliceSource.BeforeLast(':');
        int sourceIndex = int.Parse(unit.SpliceSource.AfterLast(':'));
        string sourceClass = ClassOf(Original, sourceOrig);
        string header;
        if (unit.BeforeInput is (string node, string input))
        {
            NodeDef def = Info?.Get(ClassOf(Original, node));
            bool clash = def is not null && def.OutputNames.Contains(input);
            header = $"splice {(clash ? "before " : "")}{Sel(node)}.{MemberText(input)}:";
        }
        else
        {
            string member = OutputMember(sourceClass, sourceIndex);
            NodeDef def = Info?.Get(sourceClass);
            bool clash = def is not null && def.Inputs.ContainsKey(member);
            header = sourceIndex == 0 ? $"splice {Sel(sourceOrig)}:" : $"splice {(clash ? "after " : "")}{Sel(sourceOrig)}.{member}:";
        }
        List<string> lines = [header];
        string editSource = OrigToEdit[sourceOrig];
        string spliceIn = $"{editSource}:{sourceIndex}";
        string prev = null;
        // Chain nodes need no names: each is used only by the next line, and the last one's users are what the splice rewires.
        foreach (string id in unit.Nodes)
        {
            string className = ClassOf(Edited, id);
            lines.Add("    " + FieldBlock(ClassText(className), NodeFields(id, spliceIn, prev), "    "));
            Current.Add(new SimNode(id, className, true));
            prev = $"{id}:0";
            spliceIn = null;
        }
        Statements.Add(string.Join("\n", lines));
    }

    #endregion

    #region Reporting

    /// <summary>
    /// Writes the statements as a script (empty text if there are none): at the top level, where they run at 'on final', or in an 'on raw:' block.
    /// Top level reads better, but runs before Swarm's post-cleanup step, which can remove or merge nodes (shifting selector positions, or undoing an edit);
    /// 'on raw' runs on exactly the finished workflow that was compared.
    /// </summary>
    public static string Compose(IEnumerable<string> statements, bool raw)
    {
        List<string> list = [.. statements];
        if (list.Count == 0)
        {
            return "";
        }
        StringBuilder sb = new(raw ? "on raw:\n" : "");
        foreach (string statement in list)
        {
            foreach (string line in statement.Split('\n'))
            {
                sb.Append(raw && line.Length > 0 ? "    " + line : line).Append('\n');
            }
        }
        return sb.ToString();
    }

    /// <summary>Describes the differences left between two workflows (eg the patched result and the edited file), ignoring Swarm-parameter values. Empty when they match.</summary>
    public static List<string> Remaining(JObject result, JObject edited, ObjectInfo info, Func<string, string, JToken, string> paramOf)
    {
        WorkflowDiff diff = new() { Original = result, Edited = edited, Info = info, ParamOf = paramOf };
        diff.Match();
        List<string> issues = [];
        foreach (string id in diff.NewNodes)
        {
            issues.Add($"missing node {ClassOf(edited, id)} #{id}");
        }
        foreach (string id in diff.RemovedNodes)
        {
            issues.Add($"extra node {ClassOf(result, id)} #{id}");
        }
        foreach ((string orig, string edit) in diff.OrigToEdit)
        {
            JObject was = InputsOf(result, orig);
            JObject now = InputsOf(edited, edit);
            foreach (string name in was.Properties().Select(p => p.Name).Union(now.Properties().Select(p => p.Name)))
            {
                if (!diff.SameValue(was[name], now[name]) && (was[name] is null || IsLink(was[name], result) || paramOf(orig, name, was[name]) is null))
                {
                    issues.Add($"{ClassOf(result, orig)} #{orig}.{name}: {Short(was[name])} instead of {Short(now[name])}");
                }
            }
        }
        return issues;
    }

    #endregion
}
