using System.Text.RegularExpressions;
using FlyPatch.Lang;
using Newtonsoft.Json.Linq;
using SwarmUI.Builtin_ComfyUIBackend;
using SwarmUI.Utils;

namespace FlyPatch.Runtime;

public partial class PatchRun
{
    #region Node access

    /// <summary>Gets a node's JSON object, or throws if it doesn't exist.</summary>
    public JObject NodeObj(string id)
    {
        if (G.Workflow[id] is not JObject node)
        {
            throw new FlyPatchException($"node #{id} doesn't exist (anymore)");
        }
        return node;
    }

    /// <summary>Gets a node's class_type.</summary>
    public string ClassOf(string id)
    {
        return $"{NodeObj(id)["class_type"]}";
    }

    /// <summary>Gets a node's inputs object, creating it if missing.</summary>
    public JObject Inputs(string id)
    {
        JObject node = NodeObj(id);
        if (node["inputs"] is not JObject inputs)
        {
            inputs = [];
            node["inputs"] = inputs;
        }
        return inputs;
    }

    /// <summary>Records that the patch created or modified a node on the current line.</summary>
    public void Touch(string id)
    {
        Touched[id] = CurrentLine;
        NoteLine(LineAffected, id);
    }

    /// <summary>Gets the Comfy type of an output, or null if unknown.</summary>
    public string OutputType(FlyValue output)
    {
        if (!G.Workflow.ContainsKey(output.NodeId))
        {
            return null;
        }
        NodeDef def = Info.Get(ClassOf(output.NodeId));
        if (def is null || output.OutputIndex >= def.OutputTypes.Count)
        {
            return null;
        }
        return def.OutputTypes[output.OutputIndex];
    }

    /// <summary>Returns true if two Comfy types can connect (same type, wildcard, or overlapping comma-separated unions).</summary>
    public static bool TypesCompatible(string a, string b)
    {
        if (a is null || b is null || a == "*" || b == "*" || a == b)
        {
            return true;
        }
        HashSet<string> left = [.. a.Split(',').Select(s => s.Trim())];
        return b.Split(',').Select(s => s.Trim()).Any(left.Contains);
    }

    #endregion

    #region Node creation and inputs

    /// <summary>Creates the node described by a node literal.</summary>
    public FlyValue CreateNodeFromLiteral(NodeLiteralExpr lit, Env env)
    {
        RequireGraph();
        int line = CurrentLine;
        string className = lit.ClassName;
        NodeDef def = Info.Get(className);
        if (def is null && Info.Available)
        {
            throw new FlyPatchException($"node class '{className}' is not installed on the ComfyUI backend{Fuzzy.DidYouMean(Info.Suggest(className))}{MissingNodeHint(className)}");
        }
        JObject inputs = [];
        List<(FieldAssign, FlyValue)> values = [];
        foreach (FieldAssign field in lit.Fields)
        {
            CurrentLine = field.Line;
            if (def is not null && !def.Inputs.ContainsKey(field.Name))
            {
                List<string> names = [.. def.Inputs.Keys];
                string listing = names.Count <= 12 ? $" Inputs: {string.Join(", ", names)}" : "";
                throw new FlyPatchException($"{className} has no input named '{field.Name}'{Fuzzy.DidYouMean(Fuzzy.Closest(field.Name, names, 3))}.{listing}");
            }
            values.Add((field, EvalForInput(field.Value, env, className, field.Name)));
        }
        // What dynamic dropdowns are set to (the given choice, else the default), wherever they're written: it decides which sub-inputs apply.
        JObject choices = [];
        foreach ((FieldAssign field, FlyValue value) in values)
        {
            if (value.Kind == ValueKind.String)
            {
                choices[field.Name] = value.StringValue;
            }
        }
        List<InputDef> dropdowns = def is null ? [] : [.. def.InputList.Select(i => i.Parent).Where(p => p is not null).Distinct().OrderBy(p => p.Depth)];
        foreach (InputDef parent in dropdowns)
        {
            if (parent.Required && parent.Default is not null && !choices.ContainsKey(parent.Name) && parent.AppliesTo(choices))
            {
                choices[parent.Name] = parent.Default.DeepClone();
            }
        }
        foreach ((FieldAssign field, FlyValue value) in values)
        {
            CurrentLine = field.Line;
            JToken json = CoerceForInput(className, field.Name, def?.Find(field.Name, choices), value);
            if (json is not null)
            {
                inputs[field.Name] = json;
            }
        }
        CurrentLine = line;
        if (def is not null)
        {
            foreach (InputDef inputDef in def.InputList)
            {
                if (!inputDef.Required || inputs.ContainsKey(inputDef.Name) || !inputDef.AppliesTo(inputs))
                {
                    continue;
                }
                if (inputDef.Default is not null && !inputDef.IsLinkType)
                {
                    inputs[inputDef.Name] = inputDef.Default.DeepClone();
                    continue;
                }
                throw new FlyPatchException($"{className} is missing required input '{inputDef.Name}' ({inputDef.Type})");
            }
        }
        CheckNodeCount();
        string id = G.CreateNode(className, (_, obj) => obj["inputs"] = inputs);
        Created.Add(id);
        CreatedOrder[id] = CreatedOrder.Count;
        Touch(id);
        G.UsedInputs = null;
        return FlyValue.FromNode(id);
    }

    /// <summary>Validates and converts a value for a node input. Returns null to mean "remove the input".</summary>
    public JToken CoerceForInput(string className, string inputName, InputDef inputDef, FlyValue value)
    {
        if (value.Kind == ValueKind.Null)
        {
            return null;
        }
        if (inputDef is not null)
        {
            if (inputDef.IsLinkType && inputDef.Type != "*")
            {
                if (!value.IsGraphRef)
                {
                    throw new FlyPatchException($"input '{inputName}' of {className} takes a {inputDef.Type} connection, not a {value.TypeName}");
                }
                FlyValue output = AsOutput(value, $"input '{inputName}'");
                string outType = OutputType(output);
                if (!TypesCompatible(inputDef.Type, outType))
                {
                    throw new FlyPatchException($"input '{inputName}' of {className} takes {inputDef.Type}, but #{output.NodeId} ({ClassOf(output.NodeId)}) output {output.OutputIndex} is {outType}");
                }
                return output.ToPath();
            }
            if (inputDef.Type == "INT" && value.Kind == ValueKind.Float)
            {
                long rounded = (long)Math.Round(value.FloatValue, MidpointRounding.AwayFromZero);
                Warn($"input '{inputName}' of {className} is an integer; rounded {value.ToDisplay()} to {rounded}");
                return new JValue(rounded);
            }
            if (inputDef.Type == "COMBO" && value.Kind == ValueKind.String && inputDef.Options is not null && inputDef.Options.Count > 0 && !inputDef.Options.Contains(value.StringValue))
            {
                List<string> close = Fuzzy.Closest(value.StringValue, ModelResolver.AllowedFor(G.UserInput?.SourceSession, inputDef.Options), 3);
                throw new FlyPatchException($"'{value.StringValue}' is not a valid choice for input '{inputName}' of {className}{Fuzzy.DidYouMean(close)}. For model files, use model(\"...\") to find the right name");
            }
        }
        if (value.Kind == ValueKind.Node || value.Kind == ValueKind.NodeSet)
        {
            return AsOutput(value, $"input '{inputName}'").ToPath();
        }
        CountSize(value.Size);
        JToken json = value.ToJson();
        if (value.Kind == ValueKind.List && FlyValue.IsLinkArray(json, null))
        {
            Warn($"the list given to input '{inputName}' looks like a Comfy link [id, index]; Comfy will treat it as a connection");
        }
        return json;
    }

    /// <summary>Sets (or removes, for null) an input on an existing node.</summary>
    public void SetInput(string id, string inputName, FlyValue value)
    {
        string className = ClassOf(id);
        NodeDef def = Info.Get(className);
        JObject inputs = Inputs(id);
        InputDef inputDef = def?.Find(inputName, inputs);
        if (def is not null && inputDef is null && !inputs.ContainsKey(inputName))
        {
            throw UnknownInputError(id, inputName, def);
        }
        JToken json = CoerceForInput(className, inputName, inputDef, value);
        bool rewire = FlyValue.IsLinkArray(json, null) || FlyValue.IsLinkArray(inputs[inputName], null);
        if (json is null)
        {
            inputs.Remove(inputName);
            RemovedInputs.Add($"{id}/{inputName}");
        }
        else
        {
            inputs[inputName] = json;
            RemovedInputs.Remove($"{id}/{inputName}");
        }
        MarkChanged(id, inputName, rewire);
    }

    #endregion

    #region Rerouting, removing, bypassing

    /// <summary>Returns true if the given JSON is a link to the given output.</summary>
    public static bool IsLinkTo(JToken token, string nodeId, int outputIndex)
    {
        return token is JArray arr && arr.Count == 2 && $"{arr[0]}" == nodeId && arr[1].Type == JTokenType.Integer && arr[1].Value<int>() == outputIndex;
    }

    /// <summary>
    /// Updates Swarm's tracked "current" data that points at an output, so later Swarm steps follow a reroute. Returns true if anything changed.
    /// </summary>
    /// <param name="from">The output.</param>
    /// <param name="newPath">What to point at instead.</param>
    /// <param name="nodeGoes">True if the output's node is about to be removed: then what's only kept for later (the model to put back after the sampler, @sampled, loaded models Swarm would reuse) moves too.</param>
    public bool ReplaceInTrackers(FlyValue from, JArray newPath, bool nodeGoes = false)
    {
        bool changed = false;
        bool Same(JArray path) => path is not null && IsLinkTo(path, from.NodeId, from.OutputIndex);
        WGNodeData Fix(WGNodeData data)
        {
            if (data is null)
            {
                return null;
            }
            WGNodeData result = data;
            if (Same(data.Path))
            {
                changed = true;
                result = data.WithPath(newPath);
            }
            if (Same(data.AttachedAudio?.Path))
            {
                changed = true;
                result = ReferenceEquals(result, data) ? data.Duplicate() : result;
                result.AttachedAudio = data.AttachedAudio.WithPath(newPath);
            }
            return result;
        }
        JArray FixPath(JArray path)
        {
            if (Same(path))
            {
                changed = true;
                return newPath;
            }
            return path;
        }
        // Swarm keeps the mask crop's nodes by ID, always meaning their first output.
        string FixMaskNode(string id)
        {
            if (id is not null && id == from.NodeId && from.OutputIndex == 0 && newPath[1].Value<int>() == 0)
            {
                changed = true;
                return $"{newPath[0]}";
            }
            return id;
        }
        G.CurrentModel = Fix(G.CurrentModel);
        G.CurrentTextEnc = Fix(G.CurrentTextEnc);
        G.CurrentVae = Fix(G.CurrentVae);
        G.CurrentAudioVae = Fix(G.CurrentAudioVae);
        G.CurrentMedia = Fix(G.CurrentMedia);
        G.BasicInputImage = Fix(G.BasicInputImage);
        G.FinalPrompt = FixPath(G.FinalPrompt);
        G.FinalNegativePrompt = FixPath(G.FinalNegativePrompt);
        G.FinalMask = FixPath(G.FinalMask);
        G.LoadingModel = FixPath(G.LoadingModel);
        G.LoadingClip = FixPath(G.LoadingClip);
        G.LoadingVAE = FixPath(G.LoadingVAE);
        G.FinalTrimLatent = FixPath(G.FinalTrimLatent);
        G.DynamicLoraHooks = FixPath(G.DynamicLoraHooks);
        if (G.MaskShrunkInfo is not null)
        {
            // Not the bounds node: it has several outputs, all used.
            G.MaskShrunkInfo = G.MaskShrunkInfo with
            {
                CroppedMask = FixMaskNode(G.MaskShrunkInfo.CroppedMask),
                MaskedLatent = FixMaskNode(G.MaskShrunkInfo.MaskedLatent),
                ScaledImage = FixMaskNode(G.MaskShrunkInfo.ScaledImage)
            };
        }
        for (int i = 0; i < BranchResults.Count; i++)
        {
            BranchResults[i] = FixPath(BranchResults[i]);
        }
        if (nodeGoes)
        {
            StageState state = StageState.For(G);
            state.ModelBeforeSampler = Fix(state.ModelBeforeSampler);
            state.Sampled = Fix(state.Sampled);
            RedirectCachedModels(from, newPath);
        }
        return changed;
    }

    /// <summary>The outputs Swarm's trackers (and running 'branch' blocks) currently point at (ones <see cref="ReplaceInTrackers"/> updates), as [id, index] links.</summary>
    public IEnumerable<JArray> TrackedPaths()
    {
        List<JArray> paths = [G.CurrentModel?.Path, G.CurrentTextEnc?.Path, G.CurrentVae?.Path, G.CurrentAudioVae?.Path, G.CurrentMedia?.Path, G.BasicInputImage?.Path,
            G.FinalPrompt, G.FinalNegativePrompt, G.FinalMask, G.LoadingModel, G.LoadingClip, G.LoadingVAE, .. BranchResults];
        if (CurrentHook is not HookKind.Raw)
        {
            // Only matters while there are steps left to use it.
            paths.AddRange([G.CurrentMedia?.AttachedAudio?.Path, G.BasicInputImage?.AttachedAudio?.Path, G.FinalTrimLatent, G.DynamicLoraHooks]);
            foreach (string maskNode in new[] { G.MaskShrunkInfo?.BoundsNode, G.MaskShrunkInfo?.CroppedMask, G.MaskShrunkInfo?.ScaledImage })
            {
                if (maskNode is not null)
                {
                    paths.Add([maskNode, 0]);
                }
            }
        }
        return paths.Where(p => FlyValue.IsLinkArray(p, null));
    }

    /// <summary>Node IDs that Swarm's trackers currently point at.</summary>
    public HashSet<string> TrackedNodeIds()
    {
        return [.. TrackedPaths().Select(p => $"{p[0]}")];
    }

    /// <summary>Start of the keys of models already loaded, in Swarm's <see cref="WorkflowGenerator.NodeHelpers"/>. Their values are 'id:index' of the model, CLIP and VAE, joined by ':' (empty parts where there's none).</summary>
    public const string CachedModelKey = "modelloader_";

    /// <summary>Starts of the keys of single nodes Swarm reuses (its CreateNode, VAE loaders, prompts), in its <see cref="WorkflowGenerator.NodeHelpers"/>. Their values are the node's ID.</summary>
    public static readonly string[] CachedNodeKeys = ["__generic_node__", "vaeloader-", "__cond_direct____"];

    /// <summary>The outputs of a node that are kept for later: by loaded models Swarm would reuse, as the model to put back after the sampler, or as @sampled.</summary>
    public HashSet<int> KeptOutputs(string id)
    {
        HashSet<int> outputs = [];
        foreach (string[] parts in G.NodeHelpers.Where(h => h.Key.StartsWith(CachedModelKey)).Select(h => h.Value.Split(':')))
        {
            for (int i = 0; i + 1 < parts.Length; i += 2)
            {
                if (parts[i] == id && int.TryParse(parts[i + 1], out int index))
                {
                    outputs.Add(index);
                }
            }
        }
        StageState state = StageState.For(G);
        foreach (JArray path in new[] { state.ModelBeforeSampler?.Path, state.Sampled?.Path })
        {
            if (FlyValue.IsLinkArray(path, null) && $"{path[0]}" == id)
            {
                outputs.Add(path[1].Value<int>());
            }
        }
        return outputs;
    }

    /// <summary>Points loaded models that Swarm would reuse from an output of a node that's about to be removed at another one.</summary>
    public void RedirectCachedModels(FlyValue from, JArray newPath)
    {
        foreach ((string key, string value) in G.NodeHelpers.Where(h => h.Key.StartsWith(CachedModelKey)).ToList())
        {
            string[] parts = value.Split(':');
            for (int i = 0; i + 1 < parts.Length; i += 2)
            {
                if (parts[i] == from.NodeId && parts[i + 1] == $"{from.OutputIndex}")
                {
                    parts[i] = $"{newPath[0]}";
                    parts[i + 1] = $"{newPath[1]}";
                }
            }
            G.NodeHelpers[key] = string.Join(':', parts);
        }
    }

    /// <summary>
    /// Makes Swarm forget a removed node it would otherwise reuse, so a later step (Swarm's or another extension's) that asks for the same node
    /// makes it anew instead of linking to nothing. Also the nodes it remembers as built on the removed one: they aren't anymore, and the one made
    /// anew can get the same ID (eg a LoRA for the refiner), so they'd be reused as if they were built on that.
    /// Only Swarm's own entries: other extensions' ones can mean anything.
    /// </summary>
    public void ForgetCachedNode(string id)
    {
        string promptOn = $"__cond_direct____{id}_";
        Regex linkTo = new($"\\[\\s*\"{Regex.Escape(id)}\",\\s*\\d+\\s*\\]");
        foreach ((string key, string value) in G.NodeHelpers.ToList())
        {
            bool stale = key.StartsWith(CachedModelKey) ? value.Split(':').Where((_, i) => i % 2 == 0).Contains(id)
                : CachedNodeKeys.Any(key.StartsWith) && (value == id || key.StartsWith(promptOn) || (key.StartsWith("__generic_node__") && linkTo.IsMatch(key)));
            if (stale)
            {
                G.NodeHelpers.Remove(key);
            }
        }
    }

    /// <summary>Returns the given node and every node of the workflow upstream of it.</summary>
    public static HashSet<string> AncestorsOf(JObject workflow, string id)
    {
        HashSet<string> seen = [id];
        Stack<string> todo = new([id]);
        while (todo.Count > 0)
        {
            string current = todo.Pop();
            if (workflow[current] is not JObject node || node["inputs"] is not JObject inputs)
            {
                continue;
            }
            foreach (JProperty prop in inputs.Properties())
            {
                if (FlyValue.IsLinkArray(prop.Value, workflow))
                {
                    string source = $"{prop.Value[0]}";
                    if (seen.Add(source))
                    {
                        todo.Push(source);
                    }
                }
            }
        }
        return seen;
    }

    /// <summary>Moves every consumer of one output to another, skipping nodes upstream of the new output (which would form a cycle).</summary>
    public void Reroute(FlyValue from, FlyValue to, bool warnIfUnused)
    {
        HashSet<string> skip = AncestorsOf(G.Workflow, to.NodeId);
        int count = 0;
        foreach (JProperty nodeProp in G.Workflow.Properties())
        {
            if (skip.Contains(nodeProp.Name) || nodeProp.Value["inputs"] is not JObject inputs)
            {
                continue;
            }
            foreach (JProperty input in inputs.Properties().ToList())
            {
                if (IsLinkTo(input.Value, from.NodeId, from.OutputIndex))
                {
                    inputs[input.Name] = to.ToPath();
                    MarkChanged(nodeProp.Name, input.Name, true);
                    count++;
                }
            }
        }
        bool trackers = ReplaceInTrackers(from, to.ToPath());
        if (count == 0 && !trackers && warnIfUnused)
        {
            Warn($"reroute: nothing uses {from.ToDisplay()}, so nothing changed");
        }
        G.UsedInputs = null;
    }

    /// <summary>Removes nodes, failing if anything outside the removed set still links to them.</summary>
    public void RemoveNodes(List<string> ids)
    {
        HashSet<string> removing = [.. ids];
        if (removing.Count == 0)
        {
            return;
        }
        foreach (JProperty nodeProp in G.Workflow.Properties())
        {
            if (removing.Contains(nodeProp.Name) || nodeProp.Value["inputs"] is not JObject inputs)
            {
                continue;
            }
            foreach (JProperty input in inputs.Properties())
            {
                if (FlyValue.IsLinkArray(input.Value, G.Workflow) && removing.Contains($"{input.Value[0]}"))
                {
                    string target = $"{input.Value[0]}";
                    throw new FlyPatchException($"can't remove #{target} ({ClassOf(target)}): it is still used by #{nodeProp.Name} ({nodeProp.Value["class_type"]}).{input.Name}; use 'bypass' or 'reroute' first");
                }
            }
        }
        if (BranchResults.Count > 0)
        {
            // Inside a branch, Swarm's own data is put back afterwards; only the branch's result has to stay.
            foreach (string id in removing)
            {
                if (BranchResults.Any(p => $"{p[0]}" == id))
                {
                    throw new FlyPatchException($"can't remove #{id} ({ClassOf(id)}): the branch's result comes from it; use 'bypass' to take it out of the chain");
                }
            }
        }
        else if (CurrentHook is not HookKind.Raw)
        {
            HashSet<string> tracked = TrackedNodeIds();
            foreach (string id in removing)
            {
                if (tracked.Contains(id))
                {
                    throw new FlyPatchException($"can't remove #{id} ({ClassOf(id)}): Swarm still uses it as current data for later steps; assign the slot to something else first, or use 'bypass'");
                }
            }
        }
        foreach (string id in removing)
        {
            DropNode(id);
        }
        G.UsedInputs = null;
    }

    /// <summary>Takes a node out of the workflow, noting the line that removed it (and, for the editor, keeping a copy of Swarm's own nodes).</summary>
    public void DropNode(string id)
    {
        if (IsPreview && !Created.Contains(id))
        {
            RemovedNodes[id] = (JObject)G.Workflow[id].DeepClone();
        }
        G.Workflow.Remove(id);
        Removed[id] = CurrentLine;
        NoteLine(LineAffected, id);
        Touched.Remove(id);
        ForgetCachedNode(id);
        StageState state = StageState.For(G);
        if ($"{state.ModelBeforeSampler?.Path?[0]}" == id)
        {
            // There's no model to put back after the sampler: later steps keep the sampler's.
            state.ModelBeforeSampler = null;
        }
    }

    /// <summary>Removes a node, connecting each of its used outputs straight to a matching input's source.</summary>
    public void Bypass(string id, string via)
    {
        string className = ClassOf(id);
        NodeDef def = Info.Get(className);
        JObject inputs = Inputs(id);
        HashSet<int> usedOutputs = [];
        foreach (JProperty nodeProp in G.Workflow.Properties())
        {
            if (nodeProp.Name == id || nodeProp.Value["inputs"] is not JObject otherInputs)
            {
                continue;
            }
            foreach (JProperty input in otherInputs.Properties())
            {
                if (input.Value is JArray arr && arr.Count == 2 && $"{arr[0]}" == id && arr[1].Type == JTokenType.Integer)
                {
                    usedOutputs.Add(arr[1].Value<int>());
                }
            }
        }
        foreach (JArray tracked in TrackedPaths().Where(p => $"{p[0]}" == id))
        {
            usedOutputs.Add(tracked[1].Value<int>());
        }
        foreach (int outIndex in usedOutputs)
        {
            JArray passPath = FindBypassSource(id, className, def, inputs, outIndex, via);
            FlyValue from = FlyValue.FromOutput(id, outIndex);
            foreach (JProperty nodeProp in G.Workflow.Properties())
            {
                if (nodeProp.Name == id || nodeProp.Value["inputs"] is not JObject otherInputs)
                {
                    continue;
                }
                foreach (JProperty input in otherInputs.Properties().ToList())
                {
                    if (IsLinkTo(input.Value, id, outIndex))
                    {
                        otherInputs[input.Name] = new JArray(passPath[0], passPath[1]);
                        MarkChanged(nodeProp.Name, input.Name, true);
                    }
                }
            }
            ReplaceInTrackers(from, passPath, true);
        }
        foreach (int outIndex in KeptOutputs(id).Where(o => !usedOutputs.Contains(o)))
        {
            try
            {
                ReplaceInTrackers(FlyValue.FromOutput(id, outIndex), FindBypassSource(id, className, def, inputs, outIndex, via), true);
            }
            catch (FlyPatchException)
            {
                // Nothing to pass through, and nothing in the workflow needs it: DropNode makes Swarm forget it.
            }
        }
        if (BranchResults.Count == 0 && TrackedNodeIds().Contains(id))
        {
            throw new FlyPatchException($"can't bypass #{id} ({className}): Swarm still uses it for later steps, and can't use what would replace it there");
        }
        DropNode(id);
        G.UsedInputs = null;
    }

    /// <summary>Picks the input whose source should replace output <paramref name="outIndex"/> of a bypassed node.</summary>
    public JArray FindBypassSource(string id, string className, NodeDef def, JObject inputs, int outIndex, string via)
    {
        if (via is not null)
        {
            if (!FlyValue.IsLinkArray(inputs[via], G.Workflow))
            {
                throw new FlyPatchException($"bypass: input '{via}' of #{id} ({className}) isn't connected to anything");
            }
            return (JArray)inputs[via];
        }
        if (def is not null && outIndex < def.OutputTypes.Count)
        {
            string outType = def.OutputTypes[outIndex];
            foreach (bool exact in new[] { true, false })
            {
                foreach (InputDef inputDef in def.InputList)
                {
                    if (!FlyValue.IsLinkArray(inputs[inputDef.Name], G.Workflow))
                    {
                        continue;
                    }
                    if (exact ? inputDef.Type == outType : (inputDef.Type != "*" && TypesCompatible(inputDef.Type, outType)))
                    {
                        return (JArray)inputs[inputDef.Name];
                    }
                }
            }
            throw new FlyPatchException($"bypass: #{id} ({className}) has no connected input of type {outType} to pass through; name the input to use: 'bypass {className}.inputname'");
        }
        List<JProperty> links = [.. inputs.Properties().Where(p => FlyValue.IsLinkArray(p.Value, G.Workflow))];
        if (links.Count == 1)
        {
            return (JArray)links[0].Value;
        }
        throw new FlyPatchException($"bypass: can't tell which input of #{id} ({className}) to pass through; name the input to use: 'bypass {className}.inputname'");
    }

    /// <summary>Adds an extra output (save node) for an image or latent.</summary>
    public void SaveExtra(FlyValue output, string label)
    {
        string type = OutputType(output);
        string dataType;
        if (type is null || type == "IMAGE")
        {
            dataType = WGNodeData.DT_IMAGE;
        }
        else if (type == "LATENT")
        {
            if (G.CurrentVae is null)
            {
                throw new FlyPatchException("save: can't save a latent here because no VAE is available to decode it");
            }
            dataType = WGNodeData.DT_LATENT_IMAGE;
        }
        else
        {
            throw new FlyPatchException($"save needs an IMAGE or LATENT output, got {type}");
        }
        CheckNodeCount();
        int lastId = G.LastID;
        // Always give the save node a fresh ID. Without an explicit ID, Swarm's CreateNode reuses any node with identical inputs,
        // eg its own early save of the decoded image as "9", which its final save later overwrites, so the extra output would vanish.
        string freshId = $"{G.LastID++}";
        while (G.Workflow.ContainsKey(freshId))
        {
            freshId = $"{G.LastID++}";
        }
        WGNodeData data = new(output.ToPath(), G, dataType, G.CurrentCompat());
        string saveId = data.SaveOutput(G.CurrentVae, G.CurrentAudioVae, freshId);
        for (int i = lastId; i < G.LastID; i++)
        {
            string newId = $"{i}";
            if (G.Workflow.ContainsKey(newId) && Created.Add(newId))
            {
                CreatedOrder[newId] = CreatedOrder.Count;
                Touch(newId);
            }
        }
        if (Created.Add(saveId))
        {
            CreatedOrder[saveId] = CreatedOrder.Count;
        }
        Touch(saveId);
        RecordName(label is null ? "save" : $"save \"{label}\"", FlyValue.FromNode(saveId));
        LogInfo($"FlyPatch: extra output{(label is null ? "" : $" '{label}'")} saved by node #{saveId}");
        G.UsedInputs = null;
    }

    #endregion

    #region Branches

    /// <summary>The results of the 'branch' blocks running, innermost last. Reroutes and bypasses move them like Swarm's trackers.</summary>
    public List<JArray> BranchResults = [];

    /// <summary>
    /// Remembers Swarm's tracked data (what <see cref="ReplaceInTrackers"/> updates) and which nodes it would reuse; calling the result puts them back.
    /// </summary>
    public Action SaveTrackers()
    {
        WGNodeData model = G.CurrentModel, textEnc = G.CurrentTextEnc, vae = G.CurrentVae, audioVae = G.CurrentAudioVae, media = G.CurrentMedia, initImage = G.BasicInputImage;
        JArray prompt = G.FinalPrompt, negative = G.FinalNegativePrompt, mask = G.FinalMask, loadingModel = G.LoadingModel, loadingClip = G.LoadingClip, loadingVae = G.LoadingVAE;
        JArray trimLatent = G.FinalTrimLatent, loraHooks = G.DynamicLoraHooks;
        WorkflowGenerator.ImageMaskCropData maskCrop = G.MaskShrunkInfo;
        StageState state = StageState.For(G);
        WGNodeData modelBeforeSampler = state.ModelBeforeSampler, sampled = state.Sampled;
        Dictionary<string, string> helpers = new(G.NodeHelpers);
        return () =>
        {
            G.CurrentModel = model;
            G.CurrentTextEnc = textEnc;
            G.CurrentVae = vae;
            G.CurrentAudioVae = audioVae;
            G.CurrentMedia = media;
            G.BasicInputImage = initImage;
            G.FinalPrompt = prompt;
            G.FinalNegativePrompt = negative;
            G.FinalMask = mask;
            G.LoadingModel = loadingModel;
            G.LoadingClip = loadingClip;
            G.LoadingVAE = loadingVae;
            G.FinalTrimLatent = trimLatent;
            G.DynamicLoraHooks = loraHooks;
            G.MaskShrunkInfo = maskCrop;
            state.ModelBeforeSampler = modelBeforeSampler;
            state.Sampled = sampled;
            // In place, as others may hold on to the same dictionary.
            G.NodeHelpers.Clear();
            foreach ((string key, string value) in helpers)
            {
                G.NodeHelpers[key] = value;
            }
        };
    }

    /// <summary>A copy of a map of sets, with the sets copied too.</summary>
    public static Dictionary<TKey, HashSet<string>> CopySets<TKey>(Dictionary<TKey, HashSet<string>> map)
    {
        return map.ToDictionary(p => p.Key, p => new HashSet<string>(p.Value));
    }

    /// <summary>
    /// Runs a 'branch value:' block. Its statements run on the workflow as usual; afterwards, each node the result is built from that the block
    /// changed, or that is built on a node it changed or created, becomes a copy with the changes, and the original goes back to how it was.
    /// Nodes the block left alone (eg the model loader) stay shared, so nothing loads twice. Anything else the block changed is undone, Swarm's
    /// tracked data included, so the workflow outside the branch is as it was.
    /// </summary>
    public FlyValue EvalBranch(BranchExpr branch, Env env)
    {
        RequireGraph();
        int line = CurrentLine;
        FlyValue source = AsOutput(Eval(branch.Source, env), "branch");
        JObject before = (JObject)G.Workflow.DeepClone();
        Action restoreTrackers = SaveTrackers();
        Dictionary<string, int> touchedBefore = new(Touched);
        HashSet<string> removedInputsBefore = [.. RemovedInputs];
        Dictionary<string, HashSet<string>> changedBefore = CopySets(ChangedInputs), rewiredBefore = CopySets(RewiredInputs);
        Dictionary<int, HashSet<string>> affectedBefore = CopySets(LineAffected);
        BranchResults.Add(source.ToPath());
        JArray result;
        try
        {
            WithContext("branch", () => ExecBlock(branch.Body, env));
        }
        finally
        {
            result = BranchResults[^1];
            BranchResults.RemoveAt(BranchResults.Count - 1);
        }
        CurrentLine = line;
        string resultId = $"{result[0]}";
        if (!G.Workflow.ContainsKey(resultId))
        {
            throw new FlyPatchException($"the branch's result #{resultId} was removed in the branch");
        }
        // The nodes of the result's chain that need copies: ones the block changed, and ones built on a node it changed or created.
        // (Spread from the changed nodes to what's built on them, rather than by recursion, which a long enough chain of nodes would overflow.)
        HashSet<string> chain = AncestorsOf(G.Workflow, resultId);
        Dictionary<string, List<string>> builtOn = [];
        foreach (string id in chain)
        {
            foreach (string linkSource in LinkSources(id))
            {
                if (!builtOn.TryGetValue(linkSource, out List<string> users))
                {
                    users = [];
                    builtOn[linkSource] = users;
                }
                users.Add(id);
            }
        }
        HashSet<string> differs = [.. chain.Where(id => before[id] is not JObject old || !JToken.DeepEquals(old, G.Workflow[id]))];
        Queue<string> spread = new(differs);
        while (spread.TryDequeue(out string changedId))
        {
            foreach (string user in builtOn.GetValueOrDefault(changedId) ?? [])
            {
                if (differs.Add(user))
                {
                    spread.Enqueue(user);
                }
            }
        }
        Dictionary<string, string> copies = [];
        foreach (string id in OrderNodeIds(chain.Where(id => before.ContainsKey(id) && differs.Contains(id)), CreatedOrder))
        {
            CheckNodeCount(copies.Count);
            JObject changedNode = (JObject)G.Workflow[id].DeepClone();
            copies[id] = G.CreateNode(ClassOf(id), (_, obj) =>
            {
                foreach (JProperty prop in changedNode.Properties())
                {
                    obj[prop.Name] = prop.Value;
                }
            });
        }
        // Put back every node the block changed or removed.
        foreach (JProperty prop in before.Properties())
        {
            if (G.Workflow[prop.Name] is not JObject now || !JToken.DeepEquals(now, prop.Value))
            {
                G.Workflow[prop.Name] = prop.Value.DeepClone();
            }
        }
        // The branch's own nodes (the copies, and nodes the block made for it) link to the copies.
        foreach (string id in copies.Values.Concat(chain.Where(id => !before.ContainsKey(id))))
        {
            if (G.Workflow[id]?["inputs"] is not JObject inputs)
            {
                continue;
            }
            foreach (JProperty input in inputs.Properties().ToList())
            {
                if (input.Value is JArray link && link.Count == 2 && copies.TryGetValue($"{link[0]}", out string linkCopy))
                {
                    inputs[input.Name] = new JArray(linkCopy, link[1]);
                }
            }
        }
        restoreTrackers();
        // The bookkeeping follows: the originals are as they were, the copies are this patch's new nodes.
        Dictionary<string, int> touchedAfter = Touched;
        Touched = touchedBefore;
        foreach ((string id, int touchLine) in touchedAfter)
        {
            if (!before.ContainsKey(id) && G.Workflow.ContainsKey(id))
            {
                Touched[id] = touchLine;
            }
        }
        foreach ((string original, string copyId) in copies)
        {
            Created.Add(copyId);
            CreatedOrder[copyId] = CreatedOrder.Count;
            Touched[copyId] = touchedAfter.TryGetValue(original, out int touchLine) ? touchLine : line;
        }
        foreach (string id in Removed.Keys.Where(before.ContainsKey).ToList())
        {
            Removed.Remove(id);
            RemovedNodes.Remove(id);
        }
        HashSet<string> removedInputsAfter = RemovedInputs;
        RemovedInputs = removedInputsBefore;
        foreach (string entry in removedInputsAfter.Except(removedInputsBefore))
        {
            string id = entry[..entry.IndexOf('/')];
            if (copies.TryGetValue(id, out string copyId))
            {
                RemovedInputs.Add($"{copyId}{entry[id.Length..]}");
            }
            else if (!before.ContainsKey(id))
            {
                RemovedInputs.Add(entry);
            }
        }
        ChangedInputs = changedBefore;
        RewiredInputs = rewiredBefore;
        if (IsPreview)
        {
            foreach ((int affectedLine, HashSet<string> ids) in LineAffected)
            {
                affectedBefore.TryGetValue(affectedLine, out HashSet<string> old);
                foreach (string id in ids.ToList())
                {
                    if (old is not null && old.Contains(id))
                    {
                        continue;
                    }
                    if (copies.TryGetValue(id, out string copyId))
                    {
                        ids.Remove(id);
                        ids.Add(copyId);
                    }
                    else if (before.ContainsKey(id))
                    {
                        ids.Remove(id);
                    }
                }
            }
        }
        G.UsedInputs = null;
        return FlyValue.FromOutput(copies.TryGetValue(resultId, out string resultCopy) ? resultCopy : resultId, result[1].Value<int>());
    }

    #endregion

    #region Slots

    /// <summary>Slots readable in each hook.</summary>
    public static readonly Dictionary<HookKind, HashSet<string>> ReadableSlots = new()
    {
        [HookKind.Model] = ["model", "clip", "vae"],
        [HookKind.EveryModel] = ["model", "clip", "vae"],
        [HookKind.PreSample] = ["model", "clip", "vae", "positive", "negative", "latent", "init_image", "mask"],
        [HookKind.PostSample] = ["latent", "audio", "sampled", "model", "vae", "positive", "negative"],
        [HookKind.PreDecode] = ["latent", "audio", "sampled", "vae"],
        [HookKind.Image] = ["image", "audio", "sampled", "vae", "init_image", "mask"],
        [HookKind.FinalImage] = ["media", "image", "audio", "sampled", "vae"],
        [HookKind.Raw] = []
    };

    /// <summary>Slots writable in each hook.</summary>
    public static readonly Dictionary<HookKind, HashSet<string>> WritableSlots = new()
    {
        [HookKind.Model] = ["model", "clip", "vae"],
        [HookKind.EveryModel] = ["model", "clip", "vae"],
        [HookKind.PreSample] = ["model", "positive", "negative", "latent"],
        [HookKind.PostSample] = ["latent", "audio"],
        [HookKind.PreDecode] = ["latent", "audio", "vae"],
        [HookKind.Image] = ["image", "audio"],
        [HookKind.FinalImage] = ["media", "image", "audio"],
        [HookKind.Raw] = []
    };

    /// <summary>Comfy type expected when writing each slot.</summary>
    public static readonly Dictionary<string, string> SlotTypes = new()
    {
        ["model"] = "MODEL",
        ["clip"] = "CLIP",
        ["vae"] = "VAE",
        ["positive"] = "CONDITIONING",
        ["negative"] = "CONDITIONING",
        ["latent"] = "LATENT",
        ["image"] = "IMAGE"
    };

    /// <summary>Throws if the slot isn't available in the current hook.</summary>
    public void CheckSlot(string name, bool write)
    {
        RequireGraph();
        HookKind hook = CurrentHook ?? HookKind.Raw;
        HashSet<string> allowed = (write ? WritableSlots : ReadableSlots)[hook];
        if (allowed.Contains(name))
        {
            return;
        }
        bool known = ReadableSlots.Values.Any(s => s.Contains(name));
        if (!known)
        {
            throw new FlyPatchException($"unknown slot '@{name}'. Slots: @model, @clip, @vae, @positive, @negative, @latent, @image, @audio, @sampled, @media, @init_image, @mask");
        }
        string list = allowed.Count == 0 ? "none" : string.Join(", ", allowed.Select(s => $"@{s}"));
        throw new FlyPatchException($"'@{name}' can't be {(write ? "written" : "read")} in 'on {HookInfo.Name(hook)}' ({(write ? "writable" : "readable")} there: {list})");
    }

    /// <summary>True if the current media is video-like.</summary>
    public bool MediaIsVideo()
    {
        string type = G.CurrentMedia?.DataType;
        return type == WGNodeData.DT_VIDEO || type == WGNodeData.DT_LATENT_VIDEO || type == WGNodeData.DT_LATENT_AUDIOVIDEO;
    }

    /// <summary>
    /// The current media with its video (or image) and audio apart: a joint audio-video latent (eg MiniMax H3's, right after sampling) is split
    /// the way Swarm splits it, with the audio attached to the video. Writing @latent, @image or @audio starts from this, so changing one part
    /// keeps the other. Media without joint audio comes back as it is.
    /// </summary>
    public WGNodeData SeparatedMedia()
    {
        WGNodeData media = G.CurrentMedia;
        if (media is null || media.DataType != WGNodeData.DT_LATENT_AUDIOVIDEO)
        {
            return media;
        }
        WGNodeData video = media.AsLatentImage(G.CurrentVae);
        // Swarm takes a joint latent made by LTXVConcatAVLatent apart by reading its video input, without the audio: attach that too.
        if (video.AttachedAudio is null && media.SourceNodeData is ("LTXVConcatAVLatent", JObject concatInputs) && concatInputs["audio_latent"] is JArray audioPath)
        {
            video = video.WithPath(video.Path);
            video.AttachedAudio = media.WithPath(audioPath, WGNodeData.DT_LATENT_AUDIO);
        }
        return video;
    }

    /// <summary>Reads a slot.</summary>
    public FlyValue GetSlot(string name)
    {
        CheckSlot(name, false);
        bool everyModel = CurrentHook == HookKind.EveryModel;
        switch (name)
        {
            case "model":
                return FlyValue.FromPath(everyModel ? G.LoadingModel : G.CurrentModel?.Path);
            case "clip":
                return FlyValue.FromPath(everyModel ? G.LoadingClip : G.CurrentTextEnc?.Path);
            case "vae":
                return FlyValue.FromPath(everyModel ? G.LoadingVAE : G.CurrentVae?.Path);
            case "positive":
                return FlyValue.FromPath(G.FinalPrompt);
            case "negative":
                return FlyValue.FromPath(G.FinalNegativePrompt);
            case "latent":
                if (G.CurrentMedia is null)
                {
                    return FlyValue.Null;
                }
                return FlyValue.FromPath(G.CurrentMedia.AsLatentImage(G.CurrentVae).Path);
            case "image":
                if (G.CurrentMedia is null)
                {
                    return FlyValue.Null;
                }
                return FlyValue.FromPath(G.CurrentMedia.AsRawImage(G.CurrentVae).Path);
            case "media":
                return FlyValue.FromPath(G.CurrentMedia?.Path);
            case "audio":
                return FlyValue.FromPath(SeparatedMedia()?.AttachedAudio?.Path);
            case "sampled":
                {
                    // The video part of a joint audio-video latent, the way @latent reads it (Swarm reuses the same split node, so the two compare equal).
                    WGNodeData sampled = StageState.For(G).Sampled;
                    if (sampled is null)
                    {
                        return FlyValue.Null;
                    }
                    return FlyValue.FromPath(sampled.DataType == WGNodeData.DT_LATENT_AUDIOVIDEO ? sampled.AsLatentImage(G.CurrentVae).Path : sampled.Path);
                }
            case "init_image":
                return FlyValue.FromPath(G.BasicInputImage?.Path);
            case "mask":
                return FlyValue.FromPath(G.FinalMask);
        }
        throw new FlyPatchException($"unknown slot '@{name}'");
    }

    /// <summary>Writes a slot, replacing Swarm's tracked data so later steps build on it.</summary>
    public void SetSlot(string name, FlyValue value)
    {
        CheckSlot(name, true);
        if (BranchResults.Count > 0)
        {
            throw new FlyPatchException($"slots can't be written inside a 'branch' block (it only changes copies); write the branch's result to '@{name}' instead");
        }
        FlyValue output = AsOutput(value, $"'@{name}'");
        if (SlotTypes.TryGetValue(name, out string expected))
        {
            string actual = OutputType(output);
            if (!TypesCompatible(expected, actual))
            {
                throw new FlyPatchException($"'@{name}' needs a {expected} output, but #{output.NodeId} ({ClassOf(output.NodeId)}) output {output.OutputIndex} is {actual}");
            }
        }
        JArray path = output.ToPath();
        bool everyModel = CurrentHook == HookKind.EveryModel;
        switch (name)
        {
            case "model":
                if (everyModel)
                {
                    G.LoadingModel = path;
                }
                else
                {
                    G.CurrentModel = G.CurrentModel?.WithPath(path) ?? new WGNodeData(path, G, WGNodeData.DT_MODEL, G.CurrentCompat());
                }
                return;
            case "clip":
                if (everyModel)
                {
                    G.LoadingClip = path;
                }
                else
                {
                    G.CurrentTextEnc = G.CurrentTextEnc?.WithPath(path) ?? new WGNodeData(path, G, WGNodeData.DT_TEXTENC, G.CurrentCompat());
                }
                return;
            case "vae":
                if (everyModel)
                {
                    G.LoadingVAE = path;
                }
                else
                {
                    G.CurrentVae = G.CurrentVae?.WithPath(path) ?? new WGNodeData(path, G, WGNodeData.DT_VAE, G.CurrentCompat());
                }
                return;
            case "positive":
                G.FinalPrompt = path;
                return;
            case "negative":
                G.FinalNegativePrompt = path;
                return;
            case "latent":
                {
                    // From the separated media, so audio that came with it (attached, or inside a joint latent) stays.
                    string dataType = MediaIsVideo() ? WGNodeData.DT_LATENT_VIDEO : WGNodeData.DT_LATENT_IMAGE;
                    G.CurrentMedia = SeparatedMedia()?.WithPath(path, dataType) ?? new WGNodeData(path, G, dataType, G.CurrentCompat());
                    return;
                }
            case "image":
                {
                    string dataType = MediaIsVideo() ? WGNodeData.DT_VIDEO : WGNodeData.DT_IMAGE;
                    G.CurrentMedia = SeparatedMedia()?.WithPath(path, dataType) ?? new WGNodeData(path, G, dataType, G.CurrentCompat());
                    return;
                }
            case "audio":
                {
                    WGNodeData media = SeparatedMedia() ?? throw new FlyPatchException("'@audio' can't be written: there is no current media yet");
                    string outputType = OutputType(output);
                    if (!TypesCompatible("LATENT", outputType) && !TypesCompatible("AUDIO", outputType))
                    {
                        throw new FlyPatchException($"'@audio' needs an audio latent (LATENT) or AUDIO output, but #{output.NodeId} ({ClassOf(output.NodeId)}) output {output.OutputIndex} is {outputType}");
                    }
                    string audioType = outputType == "AUDIO" ? WGNodeData.DT_AUDIO : WGNodeData.DT_LATENT_AUDIO;
                    WGNodeData withAudio = media.WithPath(media.Path);
                    withAudio.AttachedAudio = (media.AttachedAudio ?? media).WithPath(path, audioType);
                    G.CurrentMedia = withAudio;
                    return;
                }
            case "media":
                if (G.CurrentMedia is null)
                {
                    throw new FlyPatchException("'@media' can't be written: there is no current media yet");
                }
                G.CurrentMedia = G.CurrentMedia.WithPath(path);
                return;
        }
        throw new FlyPatchException($"'@{name}' can't be written");
    }

    #endregion

    #region Validation

    /// <summary>After the last hook: checks the patched graph for broken links, missing inputs and cycles.</summary>
    public void Validate()
    {
        if (Touched.Count == 0 && Removed.Count == 0)
        {
            return;
        }
        try
        {
            ValidateLinksAndInputs();
            ValidateNoCycles();
        }
        catch (Exception ex) when (ex is not SwarmUserErrorException)
        {
            throw WrapError(ex);
        }
    }

    /// <summary>Checks links and required inputs on the nodes the patch touched (and links into removed nodes).</summary>
    public void ValidateLinksAndInputs()
    {
        foreach (JProperty nodeProp in G.Workflow.Properties())
        {
            string id = nodeProp.Name;
            bool touched = Touched.TryGetValue(id, out int touchLine);
            if (nodeProp.Value["inputs"] is not JObject inputs)
            {
                continue;
            }
            foreach (JProperty input in inputs.Properties())
            {
                if (!FlyValue.IsLinkArray(input.Value, null))
                {
                    continue;
                }
                string target = $"{input.Value[0]}";
                int index = input.Value[1].Value<int>();
                if (!G.Workflow.ContainsKey(target))
                {
                    if (Removed.TryGetValue(target, out int removedLine))
                    {
                        CurrentLine = removedLine;
                        throw new FlyPatchException($"#{id} ({nodeProp.Value["class_type"]}).{input.Name} still links to #{target}, which this line removed");
                    }
                    if (touched)
                    {
                        CurrentLine = touchLine;
                        throw new FlyPatchException($"#{id} ({nodeProp.Value["class_type"]}).{input.Name} links to #{target}, which doesn't exist");
                    }
                    continue;
                }
                if (touched)
                {
                    NodeDef targetDef = Info.Get(ClassOf(target));
                    if (targetDef is not null && index >= targetDef.OutputTypes.Count)
                    {
                        CurrentLine = touchLine;
                        throw new FlyPatchException($"#{id} ({nodeProp.Value["class_type"]}).{input.Name} links to output {index} of #{target} ({ClassOf(target)}), which only has {targetDef.OutputTypes.Count} output(s)");
                    }
                }
            }
            if (touched)
            {
                NodeDef def = Info.Get($"{nodeProp.Value["class_type"]}");
                if (def is not null)
                {
                    foreach (InputDef inputDef in def.InputList)
                    {
                        // A value left over from another option of a dynamic dropdown that the chosen one doesn't have (eg SaveVideo's codec after its
                        // format changed). Only values another option does have: anything else isn't a leftover.
                        if (inputDef.Parent is not null && inputDef.Options is not null && inputDef.Default is not null && inputs[inputDef.Name] is JValue { Type: JTokenType.String } left
                            && inputDef.AppliesTo(inputs) && !inputDef.Options.Contains($"{left}") && def.Inputs[inputDef.Name].Options?.Contains($"{left}") == true)
                        {
                            CurrentLine = touchLine;
                            Warn($"'{inputDef.Name}' of #{id} ({def.ClassName}) was '{left}', which {inputDef.ParentInput} '{inputDef.ParentChoice}' doesn't have; using '{inputDef.Default}'");
                            inputs[inputDef.Name] = inputDef.Default.DeepClone();
                            MarkChanged(id, inputDef.Name, false);
                        }
                        if (inputDef.Required && !inputs.ContainsKey(inputDef.Name) && inputDef.AppliesTo(inputs))
                        {
                            CurrentLine = touchLine;
                            // A widget the workflow left out (eg one Swarm doesn't set): use its default, as 'new' nodes do, since ComfyUI requires it.
                            if (inputDef.Default is not null && !inputDef.IsLinkType)
                            {
                                inputs[inputDef.Name] = inputDef.Default.DeepClone();
                                MarkChanged(id, inputDef.Name, false);
                                continue;
                            }
                            // Without a default: an existing node that never had it stays as the workflow built it; only what the patch caused is an error.
                            if (!Created.Contains(id) && !RemovedInputs.Contains($"{id}/{inputDef.Name}"))
                            {
                                continue;
                            }
                            throw new FlyPatchException($"#{id} ({def.ClassName}) is missing required input '{inputDef.Name}' ({inputDef.Type})");
                        }
                    }
                }
            }
        }
    }

    /// <summary>Checks that the graph has no cycles.</summary>
    public void ValidateNoCycles()
    {
        Dictionary<string, int> state = [];
        foreach (JProperty root in G.Workflow.Properties())
        {
            if (state.ContainsKey(root.Name))
            {
                continue;
            }
            Stack<(string Id, IEnumerator<string> Deps)> stack = new();
            List<string> path = [];
            state[root.Name] = 1;
            path.Add(root.Name);
            stack.Push((root.Name, LinkSources(root.Name).GetEnumerator()));
            while (stack.Count > 0)
            {
                (string id, IEnumerator<string> deps) = stack.Peek();
                if (!deps.MoveNext())
                {
                    state[id] = 2;
                    stack.Pop();
                    path.RemoveAt(path.Count - 1);
                    continue;
                }
                string dep = deps.Current;
                if (!state.TryGetValue(dep, out int depState))
                {
                    state[dep] = 1;
                    path.Add(dep);
                    stack.Push((dep, LinkSources(dep).GetEnumerator()));
                }
                else if (depState == 1)
                {
                    List<string> cycle = [.. path.SkipWhile(p => p != dep)];
                    string touchedNode = cycle.FirstOrDefault(Touched.ContainsKey);
                    CurrentLine = touchedNode is null ? 0 : Touched[touchedNode];
                    throw new FlyPatchException($"the patched workflow has a cycle: {string.Join(" -> ", cycle.Select(c => $"#{c} ({ClassOf(c)})"))}");
                }
            }
        }
    }

    /// <summary>IDs of the existing nodes that a node takes inputs from.</summary>
    public IEnumerable<string> LinkSources(string id)
    {
        if (G.Workflow[id] is not JObject node || node["inputs"] is not JObject inputs)
        {
            yield break;
        }
        foreach (JProperty prop in inputs.Properties())
        {
            if (FlyValue.IsLinkArray(prop.Value, G.Workflow))
            {
                yield return $"{prop.Value[0]}";
            }
        }
    }

    #endregion
}
