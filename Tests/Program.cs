using System.Text.RegularExpressions;
using FlyPatch.Lang;
using FlyPatch.Runtime;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SwarmUI.Builtin_ComfyUIBackend;

// FlyPatch tests. Run from the extension folder (run_tests.bat / run_tests.sh do that):
//   dotnet run --project Tests/FlyPatch.Tests.csproj [-- --verbose] [-- --scripts <folder of .flyp files>]
// Also writes Tests/uitest/mock.js, the data for the editor test page (Tests/uitest/index.html).

int pass = 0, fail = 0;
bool verbose = args.Contains("--verbose");

void Check(string name, bool ok, string detail = "")
{
    if (ok)
    {
        pass++;
        if (verbose)
        {
            Console.WriteLine($"PASS {name}");
        }
    }
    else
    {
        fail++;
        Console.WriteLine($"FAIL {name} {detail}");
    }
}

// ---- 0. Optional: parse every saved script in a folder ----
int scriptsArg = Array.IndexOf(args, "--scripts");
if (scriptsArg >= 0 && scriptsArg + 1 < args.Length)
{
    foreach (string file in Directory.EnumerateFiles(args[scriptsArg + 1], "*.flyp", SearchOption.AllDirectories))
    {
        string src = File.ReadAllText(file);
        try
        {
            Parser.ParseSource(src);
            Check($"script parses: {Path.GetFileName(file)}", true);
        }
        catch (FlyPatchException ex)
        {
            Check($"script parses: {Path.GetFileName(file)}", false, ex.Format(src.Split('\n')));
        }
    }
}

// ---- 0a. Optional: read every node definition of a saved object_info (eg from a live ComfyUI) ----
int objectInfoArg = Array.IndexOf(args, "--object-info");
if (objectInfoArg >= 0 && objectInfoArg + 1 < args.Length)
{
    JObject allNodes = JObject.Parse(File.ReadAllText(args[objectInfoArg + 1]));
    int parsed = 0, failed = 0;
    HashSet<string> unhandledTypes = [];
    foreach (JProperty node in allNodes.Properties())
    {
        try
        {
            NodeDef def = NodeDef.Parse(node.Name, (JObject)node.Value);
            unhandledTypes.UnionWith(def.InputList.Select(i => i.Type).Concat(def.OutputTypes).Where(t => t.StartsWith("COMFY_") && t.EndsWith("_V3")));
            parsed++;
        }
        catch (Exception ex)
        {
            failed++;
            Console.WriteLine($"FAIL object_info: {node.Name}: {ex.Message}");
        }
    }
    Check($"object_info: all {parsed + failed} node definitions read", failed == 0);
    Console.WriteLine($"object_info: {parsed} read; ComfyUI types left as they are: {(unhandledTypes.Count == 0 ? "none" : string.Join(", ", unhandledTypes))}");
}

// ---- 0b. Every script that comes with FlyPatch (builtin/ and examples/) parses, and its name can be looked up ----
FlyPatch.FlyPatchAPI.ExtensionDir = Path.GetFullPath(".");
HashSet<string> bundledNames = [];
FlyPatch.FlyPatchAPI.AddBundledNames(bundledNames);
foreach (string name in bundledNames)
{
    string file = FlyPatch.FlyPatchAPI.BundledPathFor(name);
    string src = file is null ? "" : File.ReadAllText(file);
    try
    {
        Parser.ParseSource(src);
        Check($"bundled script parses: {name}", file is not null);
    }
    catch (FlyPatchException ex)
    {
        Check($"bundled script parses: {name}", false, ex.Format(src.Split('\n')));
    }
    Check($"bundled script name survives cleaning: {name}", FlyPatch.FlyPatchAPI.CleanName(name) == name, FlyPatch.FlyPatchAPI.CleanName(name));
}
Check("bundled: examples listed with their prefix", bundledNames.Count(n => n.StartsWith("examples/")) >= 10 && bundledNames.Contains("examples/10 sharpen with settings"), string.Join(", ", bundledNames));
Check("bundled: names map into their folder", FlyPatch.FlyPatchAPI.BundledPathFor("examples/01 sampler tweaks") == Path.Combine(Path.GetFullPath("examples"), "01 sampler tweaks.flyp")
    && FlyPatch.FlyPatchAPI.BundledPathFor("builtin/upscale/x") == Path.Combine(Path.GetFullPath("builtin"), "upscale/x.flyp"));
Check("bundled: other names aren't bundled", FlyPatch.FlyPatchAPI.BundledPathFor("sharpen") is null && FlyPatch.FlyPatchAPI.BundledPathFor("my/examples/x") is null && FlyPatch.FlyPatchAPI.BundledPathFor("builtinx/y") is null);

// ---- 1. Parse every code block in the language doc ----
string spec = File.ReadAllText("docs/FlyPatch_Language.md");
int blockNum = 0;
foreach (Match m in Regex.Matches(spec, "```\\n(.*?)```", RegexOptions.Singleline))
{
    string code = m.Groups[1].Value;
    blockNum++;
    try
    {
        Parser.ParseSource(code);
        Check($"doc block {blockNum} parses", true);
    }
    catch (FlyPatchException ex)
    {
        Check($"doc block {blockNum} parses", false, ex.Format(code.Split('\n')) + "\n---\n" + code);
    }
}

// ---- 2. Mock object_info ----
JObject Def(JObject required, string[] outputs, JObject optional = null, string[] names = null)
{
    JObject input = new() { ["required"] = required };
    if (optional is not null) input["optional"] = optional;
    return new JObject { ["input"] = input, ["output"] = new JArray(outputs), ["output_name"] = new JArray(names ?? outputs) };
}
JArray T(string type, JObject opts = null) => opts is null ? new JArray(type) : new JArray(type, opts);
JArray C(params string[] options) { JArray outer = []; outer.Add(new JArray(options)); return outer; }

ObjectInfo MockInfo()
{
    ObjectInfo info = new();
    info.Raw["CheckpointLoaderSimple"] = Def(new JObject { ["ckpt_name"] = C("x.safetensors") }, ["MODEL", "CLIP", "VAE"]);
    info.Raw["CLIPTextEncode"] = Def(new JObject { ["text"] = T("STRING"), ["clip"] = T("CLIP") }, ["CONDITIONING"]);
    info.Raw["EmptyLatentImage"] = Def(new JObject { ["width"] = T("INT", new JObject { ["default"] = 512 }), ["height"] = T("INT", new JObject { ["default"] = 512 }), ["batch_size"] = T("INT", new JObject { ["default"] = 1 }) }, ["LATENT"]);
    info.Raw["SwarmKSampler"] = Def(new JObject { ["model"] = T("MODEL"), ["noise_seed"] = T("INT"), ["steps"] = T("INT"), ["cfg"] = T("FLOAT"), ["positive"] = T("CONDITIONING"), ["negative"] = T("CONDITIONING"), ["latent_image"] = T("LATENT"), ["sigma_max"] = T("FLOAT", new JObject { ["default"] = -1 }) }, ["LATENT"], new JObject { ["model_negative"] = T("MODEL") });
    info.Raw["VAEDecode"] = Def(new JObject { ["samples"] = T("LATENT"), ["vae"] = T("VAE") }, ["IMAGE"]);
    info.Raw["VAEDecodeTiled"] = Def(new JObject { ["samples"] = T("LATENT"), ["vae"] = T("VAE"), ["tile_size"] = T("INT", new JObject { ["default"] = 512 }), ["overlap"] = T("INT", new JObject { ["default"] = 64 }) }, ["IMAGE"]);
    info.Raw["SwarmSaveImageWS"] = Def(new JObject { ["images"] = T("IMAGE"), ["bit_depth"] = C("8bit", "16bit") }, []);
    info.Raw["FreeU_V2"] = Def(new JObject { ["model"] = T("MODEL"), ["b1"] = T("FLOAT", new JObject { ["default"] = 1.3 }), ["b2"] = T("FLOAT", new JObject { ["default"] = 1.4 }), ["s1"] = T("FLOAT", new JObject { ["default"] = 0.9 }), ["s2"] = T("FLOAT", new JObject { ["default"] = 0.2 }) }, ["MODEL"]);
    info.Raw["ImageSharpen"] = Def(new JObject { ["image"] = T("IMAGE"), ["sharpen_radius"] = T("INT", new JObject { ["default"] = 1 }), ["sigma"] = T("FLOAT", new JObject { ["default"] = 1.0 }), ["alpha"] = T("FLOAT", new JObject { ["default"] = 1.0 }) }, ["IMAGE"]);
    info.Raw["ImageScaleBy"] = Def(new JObject { ["image"] = T("IMAGE"), ["upscale_method"] = C("nearest-exact", "bilinear", "lanczos"), ["scale_by"] = T("FLOAT", new JObject { ["default"] = 1.0 }) }, ["IMAGE"]);
    info.Raw["UpscaleModelLoader"] = Def(new JObject { ["model_name"] = C("4x-UltraSharp.pth", "old\\4x-UltraSharp.pth", "RealESRGAN_x4plus.pth") }, ["UPSCALE_MODEL"]);
    info.Raw["ImageUpscaleWithModel"] = Def(new JObject { ["upscale_model"] = T("UPSCALE_MODEL"), ["image"] = T("IMAGE") }, ["IMAGE"]);
    info.Raw["LoraLoader"] = Def(new JObject { ["model"] = T("MODEL"), ["clip"] = T("CLIP"), ["lora_name"] = C("detail\\add-detail-xl.safetensors", "style.safetensors"), ["strength_model"] = T("FLOAT"), ["strength_clip"] = T("FLOAT") }, ["MODEL", "CLIP"]);
    info.Raw["Image Blend (WAS)"] = Def(new JObject { ["image_a"] = T("IMAGE"), ["image_b"] = T("IMAGE"), ["blend_percentage"] = T("FLOAT") }, ["IMAGE"]);
    // A node with a dynamic dropdown (ComfyUI's DynamicCombo), as a real ComfyUI reports it (trimmed).
    info.Raw["MinimaxH3LatentUpscaler3D"] = JObject.Parse("""
    {"input": {"required": {
        "latent": ["*", {}],
        "model_name": ["COMBO", {"multiselect": false, "options": ["minimax_h3_latent_upscaler_3d_conv_v1_bf16.safetensors"]}],
        "mode": ["COMFY_DYNAMICCOMBO_V3", {"options": [
            {"key": "scale by multiplier", "inputs": {"required": {"scale": ["FLOAT", {"default": 2, "min": 1, "max": 4, "step": 0.05}]}}},
            {"key": "target dimensions", "inputs": {"required": {"width": ["INT", {"default": 1280}], "height": ["INT", {"default": 704}]}}},
            {"key": "megapixels", "inputs": {"required": {"megapixels": ["FLOAT", {"default": 1}]}}}]}],
        "align": ["INT", {"default": 32, "min": 1, "max": 512, "step": 1}],
        "device": ["COMBO", {"default": "cuda", "multiselect": false, "options": ["cuda", "rocm", "cpu"]}]}},
     "output": ["*"], "output_name": ["latent"]}
    """);
    // Nested dynamic dropdowns whose choices share sub-input names, as a real ComfyUI reports them (trimmed).
    info.Raw["CreateVideo"] = Def(new JObject { ["images"] = T("IMAGE"), ["fps"] = T("FLOAT", new JObject { ["default"] = 30 }) }, ["VIDEO"]);
    JObject Choice(string key, JObject required = null, JObject optional = null) => new() { ["key"] = key, ["inputs"] = new JObject { ["required"] = required ?? [], ["optional"] = optional ?? [] } };
    JArray Dynamic(params JObject[] choices) => new("COMFY_DYNAMICCOMBO_V3", new JObject { ["options"] = new JArray(choices) });
    JObject Codec(string key, int crf) => Choice(key, null, new JObject { ["encoding"] = Dynamic(Choice("auto"), Choice("re-encode", new JObject { ["crf"] = T("FLOAT", new JObject { ["default"] = crf }) })) });
    JObject Format(string key, params JObject[] codecs) => Choice(key, new JObject { ["codec"] = Dynamic(codecs) });
    info.Raw["SaveVideo"] = Def(new JObject
    {
        ["video"] = T("VIDEO"),
        ["filename_prefix"] = T("STRING", new JObject { ["default"] = "video/ComfyUI" }),
        ["format"] = Dynamic(Format("auto", Choice("auto"), Codec("h264", 18), Codec("av1", 24), Choice("prores")), Format("mp4", Choice("auto"), Codec("h264", 18), Codec("av1", 24)), Format("mov", Choice("prores")))
    }, ["VIDEO"]);
    // The other expanding input types, as a real ComfyUI reports them (trimmed).
    info.Raw["BatchImagesNode"] = JObject.Parse("""
    {"input": {"required": {"images": ["COMFY_AUTOGROW_V3", {"template": {"input": {"required": {"image": ["IMAGE", {}]}}, "prefix": "image", "min": 1, "max": 50}}]}},
     "output": ["IMAGE"], "output_name": ["IMAGE"]}
    """);
    info.Raw["LoadLoraModel"] = JObject.Parse("""
    {"input": {"required": {"model": ["MODEL", {}], "loras": ["COMFY_DYNAMICGROUP_V3", {"template": {"required": {
        "lora_name": ["COMBO", {"multiselect": false, "options": ["style.safetensors", "detail.safetensors"]}],
        "strength": ["FLOAT", {"default": 1, "min": -100, "max": 100, "step": 0.01}],
        "enabled": ["BOOLEAN", {"default": true}]}}, "min": 1, "max": 20, "group_name": "LoRA"}]}},
     "output": ["MODEL"], "output_name": ["MODEL"]}
    """);
    // Newer widget types (object and color values), as a real ComfyUI reports them (tooltips trimmed).
    info.Raw["ImageCropV2"] = JObject.Parse("""
    {"input": {"required": {"image": ["IMAGE", {}], "crop_region": ["BOUNDING_BOX", {"default": {"x": 0, "y": 0, "width": 512, "height": 512}, "socketless": true, "component": "ImageCrop"}]}},
     "output": ["IMAGE"], "output_name": ["IMAGE"]}
    """);
    info.Raw["PadImageNode"] = JObject.Parse("""
    {"input": {"required": {"image": ["IMAGE", {}],
        "padding_style": ["COMFY_DYNAMICCOMBO_V3", {"options": [
            {"key": "color", "inputs": {"required": {"color": ["COLOR", {"default": "#000000", "socketless": true}], "feathering": ["INT", {"default": 0, "min": 0, "max": 16384, "step": 1}]}}},
            {"key": "mirror image", "inputs": {"required": {}}}]}]}},
     "output": ["IMAGE"], "output_name": ["image"]}
    """);
    info.Raw["VideoTrim"] = JObject.Parse("""
    {"input": {"required": {"video": ["VIDEO", {}], "trim": ["VIDEO_EDIT", {"default": {"trim": {"start_time": 0.0, "duration": 0.0}}, "socketless": true, "features": ["trim"]}],
        "strict_duration": ["BOOLEAN", {"advanced": true, "default": false}]}, "hidden": {"prompt": ["PROMPT"], "extra_pnginfo": ["EXTRA_PNGINFO"]}},
     "output": ["VIDEO"], "output_name": ["VIDEO"]}
    """);
    info.Raw["LTXVEmptyLatentAudio"] = JObject.Parse("""
    {"input": {"required": {"frames_number": ["INT", {"default": 97, "min": 1, "max": 1000, "step": 1}],
        "frame_rate": ["FLOAT,INT", {"default": 25.0, "widgetType": "FLOAT", "min": 1.0, "max": 1000.0, "step": 0.01}],
        "batch_size": ["INT", {"default": 1, "min": 1, "max": 4096}], "audio_vae": ["VAE", {}]}},
     "output": ["LATENT"], "output_name": ["Latent"]}
    """);
    info.Raw["ComfySwitchNode"] = JObject.Parse("""
    {"input": {"required": {"switch": ["BOOLEAN", {"default": false}],
        "on_false": ["COMFY_MATCHTYPE_V3", {"template": {"template_id": "switch_type", "allowed_types": "IMAGE,MASK"}}],
        "on_true": ["COMFY_MATCHTYPE_V3", {"template": {"template_id": "switch_type", "allowed_types": "IMAGE,MASK"}}]}},
     "output": ["COMFY_MATCHTYPE_V3"], "output_name": ["output"]}
    """);
    return info;
}

JObject BaseWorkflow() => JObject.Parse("""
{
  "4": {"class_type": "CheckpointLoaderSimple", "inputs": {"ckpt_name": "x.safetensors"}},
  "5": {"class_type": "EmptyLatentImage", "inputs": {"width": 1024, "height": 1024, "batch_size": 1}},
  "6": {"class_type": "CLIPTextEncode", "inputs": {"text": "a cat", "clip": ["4", 1]}},
  "7": {"class_type": "CLIPTextEncode", "inputs": {"text": "", "clip": ["4", 1]}},
  "10": {"class_type": "SwarmKSampler", "inputs": {"model": ["4", 0], "noise_seed": 1, "steps": 20, "cfg": 7, "positive": ["6", 0], "negative": ["7", 0], "latent_image": ["5", 0], "sigma_max": -1}},
  "8": {"class_type": "VAEDecode", "inputs": {"samples": ["10", 0], "vae": ["4", 2]}},
  "9": {"class_type": "SwarmSaveImageWS", "inputs": {"images": ["8", 0], "bit_depth": "8bit"}}
}
""");

// Changes to the base workflow for the next Run (eg to leave an input out the way Swarm sometimes does), or null.
Action<JObject> adjustWorkflow = null;

(WorkflowGenerator, PatchRun) Run(string source, params HookKind[] hooks)
{
    WorkflowGenerator g = new() { Workflow = BaseWorkflow() };
    adjustWorkflow?.Invoke(g.Workflow);
    g.CurrentModel = new WGNodeData(["4", 0], g, WGNodeData.DT_MODEL, null);
    g.CurrentTextEnc = new WGNodeData(["4", 1], g, WGNodeData.DT_TEXTENC, null);
    g.CurrentVae = new WGNodeData(["4", 2], g, WGNodeData.DT_VAE, null);
    Script script = Parser.ParseSource(source);
    // As in the editor preview, so the editor-only data (lines, names, markers, ...) is kept for the checks.
    PatchRun run = new(g, script) { Info = MockInfo(), IsPreview = true };
    run.Plan();
    HookKind[] toRun = hooks.Length > 0 ? hooks : [HookKind.Raw];
    foreach (HookKind h in toRun)
    {
        run.RunHook(h);
    }
    run.Validate();
    return (g, run);
}

string Err(string source, params HookKind[] hooks)
{
    try
    {
        Run(source, hooks);
        return null;
    }
    catch (Exception ex)
    {
        return ex.Message;
    }
}

JToken In(WorkflowGenerator g, string id, string input) => g.Workflow[id]["inputs"][input];
string Link(JToken t) => t is JArray a ? $"{a[0]}:{a[1]}" : $"(not link: {t})";

// ---- 3. Interpreter tests ----
{
    (WorkflowGenerator g, PatchRun run) = Run("set SwarmKSampler { cfg: 4.5, steps: 30.6 }");
    Check("set block cfg", In(g, "10", "cfg").Value<double>() == 4.5);
    Check("set INT rounding", In(g, "10", "steps").Value<long>() == 31);
    Check("value set is changed, not rewired", run.ChangedInputs["10"].SetEquals(["cfg", "steps"]) && run.RewiredInputs.Count == 0);
}
{
    // A touched node missing a required widget (eg one Swarm leaves out) gets the widget's default.
    (WorkflowGenerator g, _) = Run("SwarmKSampler.sigma_max = null\nSwarmKSampler.cfg = 5");
    Check("missing required widget filled with its default", In(g, "10", "sigma_max")?.Value<double>() == -1, $"{In(g, "10", "sigma_max")}");
    // One without a default that the workflow never had stays left out, as it was built.
    adjustWorkflow = wf => ((JObject)wf["10"]["inputs"]).Remove("steps");
    string untouchedMissing = Err("SwarmKSampler.cfg = 5");
    adjustWorkflow = null;
    Check("required input the workflow never had stays left out", untouchedMissing is null, untouchedMissing);
}
{
    (_, PatchRun run) = Run("""
splice VAEDecode:
    new ImageSharpen { image: $in }
id(9).bit_depth = "8bit"
""");
    Check("splice target is rewired", run.RewiredInputs.TryGetValue("9", out HashSet<string> r) && r.SetEquals(["images"]) && !run.ChangedInputs.ContainsKey("8"), string.Join(",", run.RewiredInputs.Keys));
    Check("value change on rewired node is changed", run.ChangedInputs["9"].SetEquals(["bit_depth"]) && run.RewiredInputs["9"].SetEquals(["images"]));
    (_, PatchRun run2) = Run("""
id(9).images = VAEDecode
SwarmKSampler.cfg = 3
""");
    Check("link set by '=' is rewired", run2.RewiredInputs["9"].SetEquals(["images"]) && !run2.ChangedInputs.ContainsKey("9") && run2.ChangedInputs["10"].SetEquals(["cfg"]));
}
{
    (WorkflowGenerator g, _) = Run("CLIPTextEncode(text ~ \"cat\").text = \"a dog\"");
    Check("filter set", $"{In(g, "6", "text")}" == "a dog" && $"{In(g, "7", "text")}" == "");
}
{
    (WorkflowGenerator g, _) = Run("""
splice after VAEDecode[last]:
    new ImageSharpen { image: $in, sharpen_radius: 1, sigma: 0.5, alpha: 0.3 }
    new ImageScaleBy { image: $prev, upscale_method: "lanczos", scale_by: 1.5 }
""");
    string saveLink = Link(In(g, "9", "images"));
    string scaleId = saveLink.Split(':')[0];
    Check("splice: save -> scale", $"{g.Workflow[scaleId]["class_type"]}" == "ImageScaleBy", saveLink);
    string sharpId = Link(In(g, scaleId, "image")).Split(':')[0];
    Check("splice: scale -> sharpen", $"{g.Workflow[sharpId]["class_type"]}" == "ImageSharpen");
    Check("splice: sharpen -> decode", Link(In(g, sharpId, "image")) == "8:0");
}
{
    (WorkflowGenerator g, _) = Run("""
for dec in VAEDecode:
    tiled = new VAEDecodeTiled { samples: dec.samples, vae: dec.vae, tile_size: 768 }
    reroute dec -> tiled
""");
    string saveLink = Link(In(g, "9", "images"));
    Check("for+reroute tiled", $"{g.Workflow[saveLink.Split(':')[0]]["class_type"]}" == "VAEDecodeTiled", saveLink);
    Check("tiled default overlap filled", In(g, saveLink.Split(':')[0], "overlap").Value<int>() == 64);
}
{
    (WorkflowGenerator g, _) = Run("""
splice after VAEDecode:
    new ImageSharpen { image: $in }
bypass ImageSharpen
""");
    Check("bypass restores link", Link(In(g, "9", "images")) == "8:0");
    Check("bypass removed node", !g.Workflow.Properties().Any(p => $"{p.Value["class_type"]}" == "ImageSharpen"));
}
{
    (WorkflowGenerator g, _) = Run("""
up = new UpscaleModelLoader { model_name: model("4x-UltraSharp") }
big = new ImageUpscaleWithModel { upscale_model: up, image: VAEDecode.IMAGE }
SwarmSaveImageWS.images = big
""");
    string loaderId = Link(In(g, Link(In(g, "9", "images")).Split(':')[0], "upscale_model")).Split(':')[0];
    Check("model() tier 2 exact-no-ext", $"{In(g, loaderId, "model_name")}" == "4x-UltraSharp.pth", $"{In(g, loaderId, "model_name")}");
}
{
    string e = Err("up = new UpscaleModelLoader { model_name: model(\"UltraSharp\") }");
    Check("model() ambiguous error", e is not null && e.Contains("ambiguous"), e);
    (WorkflowGenerator g, _) = Run("up = new UpscaleModelLoader { model_name: model(\"UltraSharp\", any: true) }\nSwarmSaveImageWS.images = new ImageUpscaleWithModel { upscale_model: up, image: id(8) }");
    Check("model() any picks shortest", g.Workflow.Properties().Any(p => $"{p.Value["inputs"]?["model_name"]}" == "4x-UltraSharp.pth"));
    string e2 = Err("up = new UpscaleModelLoader { model_name: model(\"RealESRGAN_x2\") }");
    Check("model() no match suggests", e2 is not null && e2.Contains("did you mean"), e2);
    (WorkflowGenerator g3, _) = Run("lora = new LoraLoader { model: id(4).MODEL, clip: id(4).CLIP, lora_name: model(\"add-detail\"), strength_model: 0.6, strength_clip: 1 }\nSwarmKSampler.model = lora.MODEL");
    Check("model() substring in subfolder", g3.Workflow.Properties().Any(p => $"{p.Value["inputs"]?["lora_name"]}" == "detail\\add-detail-xl.safetensors"));
    Check("lora.MODEL output", Link(In(g3, "10", "model")).EndsWith(":0"));
}
{
    string LoraOf(string call)
    {
        (WorkflowGenerator g, _) = Run($"lora = new LoraLoader {{ model: id(4).MODEL, clip: id(4).CLIP, lora_name: {call}, strength_model: 0.6, strength_clip: 1 }}\nSwarmKSampler.model = lora.MODEL");
        return g.Workflow.Properties().Select(p => $"{p.Value["inputs"]?["lora_name"]}").FirstOrDefault(v => v.Length > 0);
    }
    Check("model() list: first name with a match wins", LoraOf("model([\"style\", \"add-detail\"])") == "style.safetensors", LoraOf("model([\"style\", \"add-detail\"])"));
    Check("model() list: falls through to later names", LoraOf("model([\"add-detail_bf16\", \"add-detail*\"])") == "detail\\add-detail-xl.safetensors", LoraOf("model([\"add-detail_bf16\", \"add-detail*\"])"));
    Check("model() glob without a folder matches files in subfolders by name", LoraOf("model(\"add-detail-*\")") == "detail\\add-detail-xl.safetensors");
    Check("model() name with its folder", LoraOf("model(\"detail/add-detail-xl\")") == "detail\\add-detail-xl.safetensors");
    Check("model() glob with a folder matches from a folder boundary", LoraOf("model(\"detail/add-*\")") == "detail\\add-detail-xl.safetensors");
    string wrongFolder = Err("lora = new LoraLoader { model: id(4).MODEL, clip: id(4).CLIP, lora_name: model(\"other/add-detail-xl\"), strength_model: 1, strength_clip: 1 }");
    Check("model() name in another folder doesn't match", wrongFolder is not null && wrongFolder.Contains("no match"), wrongFolder);
    Check("model() glob doesn't match inside a folder name", Match("tail/add-*") == 0 && Match("*/add-detail-xl.safetensors") == 1, $"{Match("tail/add-*")}");
    int Match(string q) => ModelResolver.Match(q, ["detail/add-detail-xl.safetensors", "style.safetensors"]).Count;
    // A model kept as downloaded, in a folder named after it (eg Hugging Face's 'name/diffusion_pytorch_model.safetensors'), is found by that name.
    List<string> inFolder = ["Civit/H3/pi_h3_2step_dwd_adapter/diffusion_pytorch_model.safetensors", "Civit/H3/other.safetensors"];
    Check("model() name finds a file in a folder of that name", ModelResolver.ResolveFirst(["pi_h3_2step_dwd_adapter_int8_convrot", "pi_h3_2step_dwd_adapter"], inFolder, false, "test") == inFolder[0]
        && ModelResolver.ResolveFirst(["pi_h3_2step_dwd_adapter_int8_convrot", "pi_h3_2step_dwd_adapter*"], inFolder, false, "test") == inFolder[0]);
    Check("folder: subfolders allowed", ModelResolver.FolderNameMatcher.IsMatch("loras/Civit/MiniMax_H3") && !ModelResolver.FolderNameMatcher.IsMatch("loras/../x"));
    (WorkflowGenerator g, _) = Run("up = new UpscaleModelLoader { model_name: model([\"nothing-like-it\", \"UltraSharp\"]) }\nSwarmSaveImageWS.images = new ImageUpscaleWithModel { upscale_model: up, image: id(8) }");
    Check("model() list: a name matching several picks the shortest", g.Workflow.Properties().Any(p => $"{p.Value["inputs"]?["model_name"]}" == "4x-UltraSharp.pth"));
    string none = Err("up = new UpscaleModelLoader { model_name: model([\"nope_bf16\", \"nope*\"]) }");
    Check("model() list: none match", none is not null && none.Contains("none of these names match") && none.Contains("[\"nope_bf16\", \"nope*\"]"), none);
    string withFrom = Err("up = new UpscaleModelLoader { model_name: model(\"nope\", from: \"https://example.com/nope.pth\") }");
    Check("model() from: named in the error", withFrom is not null && withFrom.Contains("You can get it from https://example.com/nope.pth"), withFrom);
    string emptyList = Err("up = new UpscaleModelLoader { model_name: model([]) }");
    Check("model() empty list is an error", emptyList is not null && emptyList.Contains("at least one model name"), emptyList);
}

// ---- Model sources (model(...) calls found without running) ----
{
    string script = """
splice after UNETLoader[first]:
    adapter = new "Load LakonLab Adapter" {
        model: $in,
        adapter_name: model(["a_bf16", "a_fp8*", "a*"], from: "https://huggingface.co/o/r/blob/main/a_bf16.safetensors"),
        adapter_strength: 1,
    }
lora = model(["detail_bf16", "detail*"], folder: "loras", any: true, from: "https://example.com/detail.safetensors")
LoraLoader[first].lora_name = model("style")
SwarmKSampler { sampler_name: "euler", cfg: 2 }
x = model(name_from_somewhere)
y = has_model("checked", folder: "loras")
""";
    List<ModelUse> uses = ModelSources.Find(script);
    string Uses() => string.Join(" | ", uses.Select(u => $"{string.Join(",", u.Names)} folder={u.Folder} from={u.From} at={u.Class}.{u.Input}"));
    Check("model sources: literal calls only, in order", uses.Count == 3, Uses());
    Check("model sources: list, from: and the node input", uses.Count == 3 && uses[0].Names.SequenceEqual(["a_bf16", "a_fp8*", "a*"]) && uses[0].From == "https://huggingface.co/o/r/blob/main/a_bf16.safetensors"
        && uses[0].Class == "Load LakonLab Adapter" && uses[0].Input == "adapter_name" && uses[0].Folder is null, Uses());
    Check("model sources: a variable with folder:, other named arguments skipped", uses.Count == 3 && uses[1].Folder == "loras" && uses[1].From == "https://example.com/detail.safetensors" && uses[1].Class is null, Uses());
    Check("model sources: 'X[first].input = model(...)'", uses.Count == 3 && uses[2].Class == "LoraLoader" && uses[2].Input == "lora_name" && uses[2].Names.Single() == "style", Uses());
    Check("model sources: unlexable text gives nothing", ModelSources.Find("x = model(\"unterminated").Count == 0);
    Check("model sources: an input named 'model' isn't a call", ModelSources.Find("x = new A { model: $in }").Count == 0);
}
{
    (WorkflowGenerator g, _) = Run("x = new LoraLoader { model: id(4).0, clip: id(4).1, lora_name: \"style.safetensors\", strength_model: 1, strength_clip: 1 }\nSwarmKSampler.model_negative = x.model");
    Check("lora.model means input (case)", Link(In(g, "10", "model_negative")) == "4:0", Link(In(g, "10", "model_negative")));
}
{
    string e = Err("remove VAEDecode");
    Check("remove blocked by consumer", e is not null && e.Contains("still used by #9"), e);
    string e2 = Err("SwarmKSampler.cfgg = 1");
    Check("unknown input suggestion", e2 is not null && e2.Contains("did you mean 'cfg'") && e2.Contains("line 1"), e2);
    string e3 = Err("x = new FreeU_V3 { model: id(4).0 }");
    Check("unknown class suggestion", e3 is not null && e3.Contains("FreeU_V2"), e3);
    string e4 = Err("id(4).ckpt_name = id(8).0");
    Check("cycle detected", e4 is not null && e4.Contains("cycle"), e4);
    string e5 = Err("SwarmKSampler.model = id(8)");
    Check("type mismatch", e5 is not null && e5.Contains("takes MODEL"), e5);
    string e6 = Err("on modell:\n    x = 1");
    Check("bad hook name", e6 is not null && e6.Contains("unknown hook"), e6);
    string e7 = Err("ImageScaleBy?.scale_by = 2\nVAEDecode.samples = null");
    Check("missing required after unset-by-null", e7 is not null && e7.Contains("missing required input 'samples'"), e7);
    string noDefault = Err("SwarmKSampler.steps = null");
    Check("missing required widget without a default is an error", noDefault is not null && noDefault.Contains("missing required input 'steps'"), noDefault);
    string e8 = Err("ImageScaleBy.scale_by = 2");
    Check("non-optional empty selector", e8 is not null && e8.Contains("no 'ImageScaleBy' node") && e8.Contains("add '?'"), e8);
    string e9 = Err("x = new ImageScaleBy { image: id(8), upscale_method: \"lanczoz\" }");
    Check("bad combo value", e9 is not null && e9.Contains("did you mean 'lanczos'"), e9);
}
{
    (WorkflowGenerator g, PatchRun run) = Run("""
if 1 > 0:
    n = 3
else:
    n = 4
on raw:
    SwarmKSampler.steps = n * 10 + count(*)
""");
    Check("plan if + raw hook + count(*)", In(g, "10", "steps").Value<long>() == 37, $"{In(g, "10", "steps")}");
}
{
    (WorkflowGenerator g, _) = Run("""
on model:
    @model = new FreeU_V2 { model: @model, b1: 1.3, b2: 1.4, s1: 0.9, s2: 0.2 }
""", HookKind.Model, HookKind.Raw);
    Check("slot @model write", $"{g.Workflow[$"{g.CurrentModel.Path[0]}"]["class_type"]}" == "FreeU_V2");
    string e = Err("on model:\n    @image = id(8)", HookKind.Model);
    Check("slot not writable", e is not null && e.Contains("can't be written in 'on model'"), e);
}
{
    (WorkflowGenerator g, _) = Run("x = new \"Image Blend (WAS)\" { image_a: id(8), image_b: id(8), blend_percentage: 0.5 }\nSwarmSaveImageWS.images = x");
    Check("quoted class node literal", $"{g.Workflow[Link(In(g, "9", "images")).Split(':')[0]]["class_type"]}" == "Image Blend (WAS)");
}
{
    (WorkflowGenerator g, _) = Run("set SwarmKSampler(not new) { sigma_max: 14.6 }\nVAEDecode(from SwarmKSampler[last]).vae = id(4).VAE");
    Check("not new filter + from filter", In(g, "10", "sigma_max").Value<double>() == 14.6);
}
{
    (WorkflowGenerator g, _) = Run("""
splice before SwarmKSampler[first].model:
    new FreeU_V2 { model: $in }
""");
    string id = Link(In(g, "10", "model")).Split(':')[0];
    Check("splice before", $"{g.Workflow[id]["class_type"]}" == "FreeU_V2" && Link(In(g, id, "model")) == "4:0");
}
{
    string e = Err("x = VAEDecode.samples\nlog x + 1");
    Check("arith on link errors", e is not null && e.Contains("can't use '+'"), e);
    string e2 = Err("fail \"stop \" + 3");
    Check("fail in plan", e2 is not null && e2.Contains("stop 3"), e2);
    string e3 = Err("if exists(VAEDecode):\n    x = 1");
    Check("graph in top-level if errors", e3 is not null && e3.Contains("move this 'if' inside"), e3);
}

// ---- Data for the editor test page (Tests/uitest) ----
{
    string demo = """
on model:
    @model = new FreeU_V2 { model: @model, b1: 1.3, b2: 1.4, s1: 0.9, s2: 0.2 }
set SwarmKSampler { cfg: 4.5, sigma_max: 14.6 }
splice after VAEDecode[last]:
    sharp = new ImageSharpen { image: $in, sharpen_radius: 1, sigma: 0.5, alpha: 0.3 }
    new ImageScaleBy { image: $prev, upscale_method: "lanczos", scale_by: 1.5 }
dec = VAEDecode
log "done"
""";
    (WorkflowGenerator g, PatchRun run) = Run(demo, HookKind.Model, HookKind.Raw);
    JObject preview = new()
    {
        ["original"] = BaseWorkflow(),
        ["patched"] = g.Workflow,
        ["created"] = new JArray(run.Created.ToArray()),
        ["changed"] = JObject.FromObject(run.ChangedInputs.ToDictionary(k => k.Key, v => v.Value.ToArray())),
        ["rewired"] = JObject.FromObject(run.RewiredInputs.ToDictionary(k => k.Key, v => v.Value.ToArray())),
        ["removed"] = new JObject { ["7"] = BaseWorkflow()["7"] },
        ["messages"] = new JArray(run.Messages)
    };
    JObject lineNodes = [];
    foreach (int line in run.LineAffected.Keys.Union(run.LineReferenced.Keys))
    {
        HashSet<string> affected = run.LineAffected.GetValueOrDefault(line) ?? [];
        lineNodes[$"{line}"] = new JObject { ["affected"] = new JArray(affected.ToArray()), ["referenced"] = new JArray((run.LineReferenced.GetValueOrDefault(line) ?? []).Where(i => !affected.Contains(i)).ToArray()) };
    }
    preview["line_nodes"] = lineNodes;
    preview["node_names"] = FlyPatch.FlyPatchAPI.NodeMapJson(run.NodeLabels, g.Workflow);
    preview["patched_markers"] = FlyPatch.FlyPatchAPI.NodeMapJson(run.HookMarkers, g.Workflow);
    JObject spans = [];
    foreach ((string key, (int endCol, HashSet<string> ids)) in run.Spans)
    {
        spans[key] = new JArray(endCol, new JArray(ids.ToArray()));
    }
    preview["spans"] = spans;
    preview["original_markers"] = new JObject { ["4"] = new JArray(new JObject { ["hook"] = "model", ["slot"] = "model", ["output"] = 0 }) };
    ObjectInfo info = MockInfo();
    JObject classes = [];
    foreach (string cls in info.Raw.Keys)
    {
        NodeDef def = info.Get(cls);
        JArray ins = [];
        foreach (InputDef i in def.InputList)
        {
            JArray e = [i.Name, i.Type, i.Required ? 1 : 0];
            e.Add(i.Options is not null ? new JArray(i.Options.ToArray()) : null);
            if (i.Default is not null && !i.IsLinkType) e.Add(i.Default.DeepClone());
            ins.Add(e);
        }
        JArray outs = [];
        for (int i = 0; i < def.OutputTypes.Count; i++) outs.Add(new JArray(def.OutputNames[i], def.OutputTypes[i]));
        classes[cls] = new JObject { ["i"] = ins, ["o"] = outs, ["c"] = "test" };
    }
    File.WriteAllText("Tests/uitest/mock.js", $"let mockPreview = {preview};\nlet mockClasses = {classes};\nlet mockScript = {JsonConvert.ToString(demo)};\n");
}

{
    (WorkflowGenerator g, PatchRun run) = Run("SwarmKSampler.cfg = 3\nsplice after VAEDecode:\n    new ImageSharpen { image: $in }\ndec = VAEDecode\nlog dec.samples");
    string Ids(Dictionary<int, HashSet<string>> map, int line) => map.TryGetValue(line, out HashSet<string> s) ? string.Join(",", s.Order()) : "";
    Check("line 1 affects sampler", Ids(run.LineAffected, 1) == "10", Ids(run.LineAffected, 1));
    Check("line 1 references sampler", Ids(run.LineReferenced, 1).Contains("10"), Ids(run.LineReferenced, 1));
    Check("splice line affects save node", Ids(run.LineAffected, 2).Split(',').Contains("9"), Ids(run.LineAffected, 2));
    Check("splice body line creates sharpen", Ids(run.LineAffected, 3).Length > 0 && !Ids(run.LineAffected, 3).Contains("9"), Ids(run.LineAffected, 3));
    Check("variable use references node", Ids(run.LineReferenced, 5) == "8", Ids(run.LineReferenced, 5));
}

{
    bool ParseFails(string source)
    {
        try
        {
            Parser.ParseSource(source);
            return false;
        }
        catch (FlyPatchException)
        {
            return true;
        }
    }
    Check("nesting: deep parentheses rejected", ParseFails("x = " + new string('(', 5000) + "1" + new string(')', 5000)));
    Check("nesting: deep 'not' chain rejected", ParseFails("x = " + string.Concat(Enumerable.Repeat("not ", 5000)) + "true"));
    Check("nesting: deep unary minus rejected", ParseFails("x = " + string.Concat(Enumerable.Repeat("- ", 5000)) + "1"));
    Check("nesting: normal nesting allowed", !ParseFails("x = ((1 + 2) * max(3, (4 - (5))))\ny = [1, [2, [3]]]\nif x > 1:\n    if y:\n        log -(-x)"));
    bool FolderFails(string folder)
    {
        try
        {
            ModelResolver.ListFolder(folder, "/", null);
            return false;
        }
        catch (FlyPatchException)
        {
            return true;
        }
    }
    Check("folder: '..' rejected", FolderFails("../secrets") && FolderFails("loras/../../x"));
    Check("folder: absolute paths rejected", FolderFails("C:/") && FolderFails("/etc") && FolderFails("\\\\server\\share"));
}

// ---- Node pack sources ('require node ... from') ----
{
    Check("repo url: plain", NodeSources.CleanRepoUrl("https://github.com/WASasquatch/was-node-suite-comfyui") == "https://github.com/WASasquatch/was-node-suite-comfyui");
    Check("repo url: trailing .git and slash dropped", NodeSources.CleanRepoUrl(" https://github.com/owner/repo.git/ ") == "https://github.com/owner/repo", NodeSources.CleanRepoUrl(" https://github.com/owner/repo.git/ "));
    string[] badUrls = ["http://github.com/owner/repo", "https://github.com/owner", "https://github.com/owner/repo/tree/main", "https://github.com/owner/repo --upload-pack=x",
        "https://github.com/-owner/repo", "git@github.com:owner/repo.git", "file:///C:/repo", "https://github.com/owner/repo;rm", ""];
    Check("repo url: anything else rejected", badUrls.All(u => NodeSources.CleanRepoUrl(u) is null), string.Join(" | ", badUrls.Where(u => NodeSources.CleanRepoUrl(u) is not null)));
    // Scripts' URLs are compared cleaned, so a trusted pack's URL has to be clean for its Install button to show.
    Check("trusted packs: clean URLs", FlyPatch.TrustedNodePacks.Packs.All(p => NodeSources.CleanRepoUrl(p.URL) == p.URL));
    FlyPatch.TrustedNodePacks.Register();
    FlyPatch.TrustedNodePacks.Register();
    Check("trusted packs: each one can be installed by Swarm, once", FlyPatch.TrustedNodePacks.Packs.All(p => SwarmUI.Core.InstallableFeatures.ComfyFeatures.Values.Count(f => f.URL == p.URL) == 1));
    string script = "require node \"Image Blend (WAS)\", \"Image Film Grain\" from \"https://github.com/WASasquatch/was-node-suite-comfyui.git\"\nrequire node \"ColorMatch\"\non final_image:\n\t@image = new \"Image Film Grain\" { image: @image }\n\tx = new ImageSharpen { image: @image }\n";
    Script parsed = Parser.ParseSource(script);
    RequireStmt firstRequire = (RequireStmt)parsed.Statements[0];
    Check("require from: parsed and cleaned", firstRequire.Nodes && firstRequire.Items.Count == 2 && firstRequire.Source == "https://github.com/WASasquatch/was-node-suite-comfyui", firstRequire.Source);
    Check("require from: optional", ((RequireStmt)parsed.Statements[1]).Source is null);
    bool fromFails;
    try
    {
        Parser.ParseSource("require node \"X\" from \"https://github.com/owner/repo --upload-pack=evil\"");
        fromFails = false;
    }
    catch (FlyPatchException)
    {
        fromFails = true;
    }
    Check("require from: bad URL is a parse error", fromFails);
    List<(string Node, string Source)> found = NodeSources.Find(script);
    string Found() => string.Join("; ", found.Select(f => $"{f.Node}={f.Source}"));
    Check("node sources: required and created nodes, in order", found.Select(f => f.Node).SequenceEqual(["Image Blend (WAS)", "Image Film Grain", "ColorMatch", "ImageSharpen"]), Found());
    Check("node sources: sources from the require line", found[0].Source == "https://github.com/WASasquatch/was-node-suite-comfyui" && found[1].Source == found[0].Source && found[2].Source is null && found[3].Source is null, Found());
    Check("node sources: a 'new' before the require still gets the source", NodeSources.Find("x = new A { }\nrequire node \"A\" from \"https://github.com/o/r\"").Single().Source == "https://github.com/o/r");
    Check("node sources: unlexable text gives nothing", NodeSources.Find("x = \"unterminated").Count == 0);
    Check("node sources: selector filter '(new)' isn't a node", NodeSources.Find("set SwarmKSampler(new) { cfg: 2 }").Count == 0);
    string withSource = Err("require node \"Image Film Grain\" from \"https://github.com/WASasquatch/was-node-suite-comfyui\"");
    Check("missing node error names the source", withSource is not null && withSource.Contains("It comes from https://github.com/WASasquatch/was-node-suite-comfyui"), withSource);
    string withoutSource = Err("x = new NotInstalledAnywhere { }");
    Check("missing node error explains manual install", withoutSource is not null && withoutSource.Contains("ComfyUI-Manager") && withoutSource.Contains("from \"<repository URL>\""), withoutSource);
}

// ---- Several scripts in one parameter (ScriptList) ----
{
    string rs = "\u001E", esc = "\u001B";
    Check("script list: one script is written as it is", ScriptList.Join(["a = 1\nlog a\n"]) == "a = 1\nlog a\n" && ScriptList.Split("a = 1\nlog a\n").Single() == "a = 1\nlog a\n");
    Check("script list: a plain value is one entry, null none", ScriptList.Split("x").Count == 1 && ScriptList.Split("").Single() == "" && ScriptList.Split(null).Count == 0);
    string joined = ScriptList.Join(["first\n", "second", ""]);
    Check("script list: joined by the separator on its own line", joined == $"first\n\n{rs}\nsecond\n{rs}\n", joined.Replace(rs, "<RS>"));
    Check("script list: round trip keeps line breaks and empty entries", ScriptList.Split(joined).SequenceEqual(["first\n", "second", ""]), string.Join("|", ScriptList.Split(joined)));
    string[] tricky = [$"has {rs} a separator", $"has {esc} an escape", $"{rs}{esc}{rs}", "\n", "\n\nboth ends\n\n"];
    List<string> back = ScriptList.Split(ScriptList.Join(tricky));
    Check("script list: special characters and edge line breaks survive", back.SequenceEqual(tricky), string.Join(" | ", back.Select(b => b.Replace(rs, "<RS>").Replace(esc, "<ESC>").Replace("\n", "\\n"))));
    List<FlyPatch.FlyPatchExtension.GroupScript> group = FlyPatch.FlyPatchExtension.GroupScripts(ScriptList.Join(["a", "", "c"]), ScriptList.Join(["A", "", "C"]), ScriptList.Join(["x=1", "", ""]));
    Check("group scripts: entries line up, a 'None' row keeps its place", group.Count == 3 && group[0] == new FlyPatch.FlyPatchExtension.GroupScript("A", "a", "x=1") && group[1] == new FlyPatch.FlyPatchExtension.GroupScript("", "", "")
        && group[2] == new FlyPatch.FlyPatchExtension.GroupScript("C", "c", ""), string.Join("; ", group));
    List<FlyPatch.FlyPatchExtension.GroupScript> uneven = FlyPatch.FlyPatchExtension.GroupScripts(ScriptList.Join(["a", "b"]), "only-first-name", null);
    Check("group scripts: an entry a parameter lacks counts as empty", uneven.Count == 2 && uneven[0].Name == "only-first-name" && uneven[1].Name == "" && uneven[1].Settings == "", string.Join("; ", uneven));
    List<FlyPatch.FlyPatchExtension.GroupScript> nameOnly = FlyPatch.FlyPatchExtension.GroupScripts("", ScriptList.Join(["", "saved/one"]), "");
    Check("group scripts: a name without text is kept (its saved script runs)", nameOnly.Count == 2 && nameOnly[1].Name == "saved/one" && nameOnly[1].Text == "", string.Join("; ", nameOnly));
    Check("group scripts: nothing at all is one empty row", FlyPatch.FlyPatchExtension.GroupScripts("", "", "").Single() == new FlyPatch.FlyPatchExtension.GroupScript("", "", ""));
}

// ---- Audio with video media (eg MiniMax H3's joint audio-video latents) ----
{
    SwarmUI.Text2Image.T2IModelCompatClass av = new() { ID = "test-av", HasJointAVLatents = true };
    (WorkflowGenerator, PatchRun) AvRun(string source, JObject extraNode = null)
    {
        WorkflowGenerator g = new() { Workflow = BaseWorkflow() };
        g.CurrentVae = new WGNodeData(["4", 2], g, WGNodeData.DT_VAE, av);
        string mediaId = "10";
        if (extraNode is not null)
        {
            g.Workflow["30"] = extraNode;
            mediaId = "30";
        }
        g.CurrentMedia = new WGNodeData([mediaId, 0], g, WGNodeData.DT_LATENT_AUDIOVIDEO, av);
        PatchRun run = new(g, Parser.ParseSource(source)) { Info = MockInfo(), IsPreview = true };
        run.Plan();
        run.RunHook(HookKind.PostSample);
        return (g, run);
    }
    (WorkflowGenerator gl, _) = AvRun("on post_sample:\n    @latent = id(5)");
    string split = $"{gl.CurrentMedia.AttachedAudio?.Path?[0]}";
    Check("audio: writing @latent over a joint latent keeps its audio", gl.CurrentMedia.DataType == WGNodeData.DT_LATENT_VIDEO && $"{gl.CurrentMedia.Path[0]}" == "5"
        && $"{gl.Workflow[split]?["class_type"]}" == "LTXVSeparateAVLatent" && $"{gl.CurrentMedia.AttachedAudio.Path[1]}" == "1", gl.CurrentMedia.AttachedAudio?.Path?.ToString(Formatting.None));
    (WorkflowGenerator gc, _) = AvRun("on post_sample:\n    @latent = id(5)", JObject.Parse("""{"class_type": "LTXVConcatAVLatent", "inputs": {"video_latent": ["10", 0], "audio_latent": ["7", 0]}}"""));
    Check("audio: a joint latent from LTXVConcatAVLatent keeps its audio input", $"{gc.CurrentMedia.AttachedAudio?.Path?[0]}" == "7", gc.CurrentMedia.AttachedAudio?.Path?.ToString(Formatting.None));
    (WorkflowGenerator ga, PatchRun ra) = AvRun("on post_sample:\n    log @audio\n    @audio = id(5)");
    Check("audio: @audio reads the audio part and replaces it", ra.Messages.Any(m => $"{m["text"]}".EndsWith(".1")) && $"{ga.CurrentMedia.AttachedAudio?.Path?[0]}" == "5" && ga.CurrentMedia.AttachedAudio.DataType == WGNodeData.DT_LATENT_AUDIO,
        string.Join(" | ", ra.Messages.Select(m => $"{m["text"]}")));
    string wrongType = null;
    try
    {
        AvRun("on post_sample:\n    @audio = id(4).MODEL");
    }
    catch (Exception ex)
    {
        wrongType = ex.Message;
    }
    Check("audio: @audio refuses other types", wrongType is not null && wrongType.Contains("needs an audio latent"), wrongType);
}

// ---- Build stages shared by a generation's scripts: the main sampler's own model, @sampled ----
{
    // Runs the hooks the way FlyPatchExtension.RunHook does, with the stage state around each.
    (WorkflowGenerator, PatchRun) StagedRun(string source, Action<WorkflowGenerator> setup, params HookKind[] hooks)
    {
        WorkflowGenerator g = new() { Workflow = BaseWorkflow() };
        g.CurrentModel = new WGNodeData(["4", 0], g, WGNodeData.DT_MODEL, null);
        g.CurrentVae = new WGNodeData(["4", 2], g, WGNodeData.DT_VAE, null);
        setup?.Invoke(g);
        PatchRun run = new(g, Parser.ParseSource(source)) { Info = MockInfo(), IsPreview = true };
        run.Plan();
        foreach (HookKind hook in hooks)
        {
            StageState.BeforeHook(g, hook);
            run.RunHook(hook);
            StageState.AfterHook(g, hook);
        }
        return (g, run);
    }
    (WorkflowGenerator gs, _) = StagedRun("on pre_sample:\n    @model = new FreeU_V2 { model: @model }", null, HookKind.Model, HookKind.PreSample);
    string samplerModel = $"{gs.CurrentModel.Path[0]}";
    StageState.BeforeHook(gs, HookKind.PostSample);
    Check("stages: a model from 'on pre_sample' is the main sampler's only", $"{gs.Workflow[samplerModel]["class_type"]}" == "FreeU_V2" && $"{gs.CurrentModel.Path[0]}" == "4", gs.CurrentModel.Path.ToString(Formatting.None));
    (WorkflowGenerator gm, _) = StagedRun("on model:\n    @model = new FreeU_V2 { model: @model }", null, HookKind.Model, HookKind.PreSample, HookKind.PostSample);
    Check("stages: a model from 'on model' stays for everything", $"{gm.Workflow[$"{gm.CurrentModel.Path[0]}"]["class_type"]}" == "FreeU_V2");
    (WorkflowGenerator gw, _) = StagedRun("on pre_sample:\n    @model = new FreeU_V2 { model: @model }", null, HookKind.PreSample);
    gw.CurrentModel = gw.CurrentModel.WithPath(["7", 0]);
    StageState.BeforeHook(gw, HookKind.PostSample);
    Check("stages: a model Swarm's sampler step changed is left as it is", $"{gw.CurrentModel.Path[0]}" == "7");
    // A LoRA on the current model, as Swarm would have it before the sampler.
    void WithLora(WorkflowGenerator g)
    {
        g.Workflow["20"] = JObject.Parse("""{"class_type": "LoraLoader", "inputs": {"model": ["4", 0], "clip": ["4", 1], "lora_name": "style.safetensors", "strength_model": 1, "strength_clip": 1}}""");
        g.CurrentModel = new WGNodeData(["20", 0], g, WGNodeData.DT_MODEL, null);
    }
    // A model patch given to Swarm in 'on model' is Swarm's from then on (here it's also the model put back after the sampler): no later
    // build stage can bypass or remove it.
    string StagedError(string source)
    {
        try
        {
            StagedRun(source, WithLora, HookKind.Model, HookKind.PreSample, HookKind.PostSample);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }
    string givenBypass = StagedError("on model:\n    @model = new FreeU_V2 { model: @model }\non pre_sample:\n    bypass FreeU_V2(new)");
    Check("stages: a node given to Swarm in 'on model' can't be bypassed in 'on pre_sample'", givenBypass is not null && givenBypass.Contains("gave it to Swarm through a slot"), givenBypass);
    string givenRemove = StagedError("on model:\n    @model = new FreeU_V2 { model: @model }\non pre_sample:\n    @model = new FreeU_V2 { model: id(4).MODEL }\n    remove FreeU_V2(new)[0]");
    Check("stages: nor removed, even once nothing links to it", givenRemove is not null && givenRemove.Contains("gave it to Swarm through a slot"), givenRemove);
    (WorkflowGenerator gz, _) = StagedRun("on model:\n    @model = new FreeU_V2 { model: @model }\non pre_sample:\n    @model = new FreeU_V2 { model: id(4).MODEL }", WithLora, HookKind.Model, HookKind.PreSample, HookKind.PostSample);
    Check("stages: the model put back after the sampler is the one 'on model' gave", gz.Workflow.Properties().Count(p => $"{p.Value["class_type"]}" == "FreeU_V2") == 2
        && Link(gz.Workflow[$"{gz.CurrentModel.Path[0]}"]?["inputs"]?["model"]) == "20:0", Link(gz.CurrentModel.Path));
    SwarmUI.Text2Image.T2IModelCompatClass av = new() { ID = "test-av-stages", HasJointAVLatents = true };
    (WorkflowGenerator ga, PatchRun ra) = StagedRun("on post_sample:\n    log @latent == @sampled\n    @latent = id(5)\non pre_decode:\n    log @latent == @sampled\n    log @sampled",
        g =>
        {
            g.CurrentVae = new WGNodeData(["4", 2], g, WGNodeData.DT_VAE, av);
            g.CurrentMedia = new WGNodeData(["10", 0], g, WGNodeData.DT_LATENT_AUDIOVIDEO, av);
        }, HookKind.PostSample, HookKind.PreDecode);
    List<string> logged = [.. ra.Messages.Select(m => $"{m["text"]}")];
    Check("stages: @sampled is the main sampler's latent, as @latent reads it", logged.Count == 3 && logged[0] == "true" && logged[1] == "false"
        && $"{ga.Workflow[logged[2].TrimStart('#').Split('.')[0]]?["class_type"]}" == "LTXVSeparateAVLatent", string.Join(" | ", logged));
    string notHere = Err("on pre_sample:\n    log @sampled", HookKind.PreSample);
    Check("stages: @sampled isn't there before the sampler", notHere is not null && notHere.Contains("can't be read"), notHere);
}

// ---- branch: change copies of what a value is built from ----
{
    // Swarm's chain: loader #4 -> LoRA #20 -> the sampler, with the model slot on the LoRA.
    void LoraChain(JObject workflow)
    {
        workflow["20"] = JObject.Parse("""{"class_type": "LoraLoader", "inputs": {"model": ["4", 0], "clip": ["4", 1], "lora_name": "style.safetensors", "strength_model": 1, "strength_clip": 1}}""");
        workflow["10"]["inputs"]["model"] = new JArray("20", 0);
    }
    (WorkflowGenerator, PatchRun) BranchRun(string source)
    {
        WorkflowGenerator g = new() { Workflow = BaseWorkflow() };
        LoraChain(g.Workflow);
        g.CurrentModel = new WGNodeData(["20", 0], g, WGNodeData.DT_MODEL, null);
        PatchRun run = new(g, Parser.ParseSource(source)) { Info = MockInfo(), IsPreview = true };
        run.Plan();
        run.RunHook(HookKind.PreSample);
        run.Validate();
        return (g, run);
    }
    (WorkflowGenerator gb, PatchRun rb) = BranchRun("on pre_sample:\n    @model = branch @model:\n        splice after CheckpointLoaderSimple[first].MODEL:\n            new FreeU_V2 { model: $in }");
    string copy = $"{gb.CurrentModel.Path[0]}";
    JToken copyModel = gb.Workflow[copy]?["inputs"]?["model"];
    Check("branch: the result is a copy of the chain with the change", copy != "20" && $"{gb.Workflow[copy]?["class_type"]}" == "LoraLoader" && copyModel is JArray
        && $"{gb.Workflow[$"{copyModel[0]}"]?["class_type"]}" == "FreeU_V2" && Link(gb.Workflow[$"{copyModel[0]}"]["inputs"]["model"]) == "4:0", gb.Workflow.ToString(Formatting.None));
    Check("branch: Swarm's chain stays as it was", Link(In(gb, "20", "model")) == "4:0" && Link(In(gb, "10", "model")) == "20:0" && Link(In(gb, "6", "clip")) == "4:1");
    Check("branch: the loader is shared, not copied", gb.Workflow.Properties().Count(p => $"{p.Value["class_type"]}" == "CheckpointLoaderSimple") == 1);
    Check("branch: the copy counts as the patch's node", rb.Created.Contains(copy) && rb.Touched.ContainsKey(copy) && !rb.Touched.ContainsKey("20") && !rb.RewiredInputs.ContainsKey("20"));
    (WorkflowGenerator ge, _) = BranchRun("on pre_sample:\n    @model = branch @model:\n        splice after LoraLoader[first].MODEL:\n            new FreeU_V2 { model: $in }");
    string end = $"{ge.CurrentModel.Path[0]}";
    Check("branch: splicing after the value itself moves the result", $"{ge.Workflow[end]?["class_type"]}" == "FreeU_V2" && Link(ge.Workflow[end]["inputs"]["model"]) == "20:0" && Link(In(ge, "10", "model")) == "20:0");
    (WorkflowGenerator gn, PatchRun rn) = BranchRun("on pre_sample:\n    x = branch @model:\n        log 1\n    log x");
    Check("branch: nothing changed is the value itself", rn.Messages.Any(m => $"{m["text"]}" == "#20.0") && gn.Workflow.Properties().Count() == BaseWorkflow().Properties().Count() + 1,
        string.Join(" | ", rn.Messages.Select(m => $"{m["text"]}")));
    (WorkflowGenerator gf, _) = BranchRun("on pre_sample:\n    @model = branch @model:\n        splice after CheckpointLoaderSimple(in @model).MODEL:\n            new FreeU_V2 { model: $in }");
    JToken found = gf.Workflow[$"{gf.CurrentModel.Path[0]}"]?["inputs"]?["model"];
    Check("branch: the loader found by 'in @model', as the pi-H3 scripts do", $"{gf.Workflow[$"{gf.CurrentModel.Path[0]}"]?["class_type"]}" == "LoraLoader" && found is JArray
        && $"{gf.Workflow[$"{found[0]}"]?["class_type"]}" == "FreeU_V2" && Link(In(gf, "20", "model")) == "4:0", gf.Workflow.ToString(Formatting.None));
    (WorkflowGenerator gq, PatchRun rq) = BranchRun("on pre_sample:\n    x = branch @model:\n        splice after @model:\n            new FreeU_V2 { model: $in }\n    log x");
    string freeu = gq.Workflow.Properties().FirstOrDefault(p => $"{p.Value["class_type"]}" == "FreeU_V2")?.Name;
    Check("branch: 'splice after @slot' inside moves only the branch's result", freeu is not null && rq.Messages.Any(m => $"{m["text"]}" == $"#{freeu}.0")
        && Link(In(gq, freeu, "model")) == "20:0" && Link(In(gq, "10", "model")) == "20:0" && Link(gq.CurrentModel.Path) == "20:0", string.Join(" | ", rq.Messages.Select(m => $"{m["text"]}")));
    string slotInBranch = null;
    try
    {
        BranchRun("on pre_sample:\n    x = branch @model:\n        @model = id(4).MODEL");
    }
    catch (Exception ex)
    {
        slotInBranch = ex.Message;
    }
    Check("branch: slots can't be written inside", slotInBranch is not null && slotInBranch.Contains("inside a 'branch' block"), slotInBranch);
    Check("branch: a variable named branch still works", Parser.ParseSource("branch = 1\nx = branch + 1\ny = branch\nz = branch or x").Statements.Count == 4);
}

// ---- require model_class ----
{
    RequireStmt rc = (RequireStmt)Parser.ParseSource("require model_class \"minimax-h3\", \"flux-1*\"\nlog 1").Statements[0];
    Check("model_class: parsed", rc.ModelClasses is not null && rc.ModelClasses.SequenceEqual(["minimax-h3", "flux-1*"]) && !rc.Nodes, string.Join(",", rc.ModelClasses ?? []));
    Check("model_class: other requires aren't it", ((RequireStmt)Parser.ParseSource("require node \"X\"").Statements[0]).ModelClasses is null);
    Check("model_class: found without running", NodeSources.FindModelClasses("# x\nrequire model_class \"a\", \"b\"\nrequire node \"X\"\nrequire model_class \"c\"").SequenceEqual(["a", "b", "c"]));
    Check("model_class: none found", NodeSources.FindModelClasses("require node \"X\"\nx = 1").Count == 0);
    SwarmUI.Text2Image.T2IModel Fake(string name, string cls, string compat, string clsName)
    {
        SwarmUI.Text2Image.T2IModel m = (SwarmUI.Text2Image.T2IModel)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SwarmUI.Text2Image.T2IModel));
        m.Name = name;
        m.ModelClass = cls is null ? null : new SwarmUI.Text2Image.T2IModelClass() { ID = cls, Name = clsName, CompatClass = new SwarmUI.Text2Image.T2IModelCompatClass() { ID = compat } };
        return m;
    }
    SwarmUI.Text2Image.T2IModel h3 = Fake("MiniMaxH3/h3", "minimax-h3", "minimax-h3", "MiniMax H3");
    SwarmUI.Text2Image.T2IModel h3Image = Fake("MiniMaxH3/h3img", "minimax-h3-image", "minimax-h3-image", "MiniMax H3 Image");
    SwarmUI.Text2Image.T2IModel flux = Fake("flux/dev", "flux-1-dev", "flux-1", "Flux.1 Dev");
    Check("model_class: family matches", ModelClassCheck.Matches("minimax-h3", h3) && ModelClassCheck.Matches("MiniMax-H3", h3));
    Check("model_class: another family doesn't (H3 image isn't H3)", !ModelClassCheck.Matches("minimax-h3", h3Image) && !ModelClassCheck.Matches("minimax-h3", flux));
    Check("model_class: exact architecture and globs", ModelClassCheck.Matches("flux-1-dev", flux) && ModelClassCheck.Matches("flux-*", flux) && !ModelClassCheck.Matches("flux-2*", flux));
    string mismatch = ModelClassCheck.Mismatch(["minimax-h3"], flux);
    Check("model_class: mismatch names what the script is for and what the model is", mismatch is not null && mismatch.Contains("'minimax-h3'") && mismatch.Contains("'flux/dev'") && mismatch.Contains("Flux.1 Dev ('flux-1')"), mismatch);
    Check("model_class: any of several will do", ModelClassCheck.Mismatch(["flux-1", "minimax-h3"], h3) is null);
    Check("model_class: an unknown model isn't refused", ModelClassCheck.Mismatch(["minimax-h3"], Fake("x", null, null, null)) is null && ModelClassCheck.Mismatch(["minimax-h3"], null) is null);
    (_, PatchRun noModel) = Run("require model_class \"minimax-h3\"\nSwarmKSampler.cfg = 2");
    Check("model_class: without a known model it warns instead of stopping", noModel.Messages.Any(m => $"{m["kind"]}" == "warning" && $"{m["text"]}".Contains("require model_class")));
}

// ---- Models the user's role doesn't allow ----
{
    T New<T>() => (T)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(T));
    SwarmUI.Accounts.Session SessionWith(string whitelist, string blacklist)
    {
        SwarmUI.Accounts.Session session = New<SwarmUI.Accounts.Session>();
        session.User = New<SwarmUI.Accounts.User>();
        session.User.CalculatedRole = new SwarmUI.Accounts.Role("test");
        session.User.CalculatedRole.Data.ModelWhitelist = whitelist is null ? [] : [whitelist];
        session.User.CalculatedRole.Data.ModelBlacklist = blacklist is null ? [] : [blacklist];
        return session;
    }
    SwarmUI.Text2Image.T2IModelHandler loraSet = New<SwarmUI.Text2Image.T2IModelHandler>();
    loraSet.Models = new() { ["detail/add-detail-xl.safetensors"] = null, ["style.safetensors"] = null };
    SwarmUI.Text2Image.T2IModelHandler mainSet = New<SwarmUI.Text2Image.T2IModelHandler>();
    SwarmUI.Text2Image.T2IModel hiddenFlux = New<SwarmUI.Text2Image.T2IModel>();
    hiddenFlux.Name = "detail/flux.safetensors";
    hiddenFlux.ModelClass = new SwarmUI.Text2Image.T2IModelClass() { ID = "flux-1-dev", Name = "Flux.1 Dev", CompatClass = new SwarmUI.Text2Image.T2IModelCompatClass() { ID = "flux-1" } };
    mainSet.Models = new() { ["detail/flux.safetensors"] = hiddenFlux };
    SwarmUI.Core.Program.T2IModelSets["LoRA"] = loraSet;
    SwarmUI.Core.Program.T2IModelSets["Stable-Diffusion"] = mainSet;
    SwarmUI.Accounts.Session free = SessionWith(null, null), noDetail = SessionWith(null, "detail/"), onlyDetail = SessionWith("detail/", null);
    string List(List<string> names) => string.Join(",", names);
    Check("allowed: without restrictions, everything", List(ModelResolver.ListFolder("loras", "/", free)) == "detail/add-detail-xl.safetensors,style.safetensors" && List(ModelResolver.ListFolder("loras", "/", null)) == List(ModelResolver.ListFolder("loras", "/", free)));
    Check("allowed: a blacklisted folder isn't listed, whichever separator the backend uses", List(ModelResolver.ListFolder("loras", "/", noDetail)) == "style.safetensors" && List(ModelResolver.ListFolder("loras", "\\", noDetail)) == "style.safetensors" && ModelResolver.ListFolder("loras/detail", "/", noDetail).Count == 0);
    Check("allowed: with a whitelist, only those", List(ModelResolver.ListFolder("loras", "\\", onlyDetail)) == "detail\\add-detail-xl.safetensors");
    Check("allowed: choices that aren't Swarm's models always stay", List(ModelResolver.AllowedFor(onlyDetail, ["euler", "4x-UltraSharp.pth", "style.safetensors"])) == "euler,4x-UltraSharp.pth");
    string RunAs(SwarmUI.Accounts.Session session, string source)
    {
        WorkflowGenerator g = new() { Workflow = BaseWorkflow() };
        SwarmUI.Text2Image.T2IParamInput input = New<SwarmUI.Text2Image.T2IParamInput>();
        input.SourceSession = session;
        PatchRun run = new(g, Parser.ParseSource(source)) { Info = MockInfo(), IsPreview = true };
        g.UserInput = input;
        try
        {
            run.Plan();
            run.RunHook(HookKind.Raw);
            return run.Globals.Vars.TryGetValue("x", out FlyValue x) ? x.ToDisplay() : "done";
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }
    Check("allowed: model() finds models the user may use", RunAs(free, "x = model(\"add-detail\", folder: \"loras\")").EndsWith("add-detail-xl.safetensors") && RunAs(noDetail, "x = model(\"*\", folder: \"loras\")") == "style.safetensors");
    string hidden = RunAs(noDetail, "x = model(\"add-detail\", folder: \"loras\")");
    Check("allowed: model() doesn't find or name others", hidden.Contains("no match") && !hidden.Contains("add-detail-xl"), hidden);
    Check("allowed: has_model() doesn't either", RunAs(noDetail, "x = has_model(\"add-detail\", folder: \"loras\")") == "false" && RunAs(free, "x = has_model(\"add-detail\", folder: \"loras\")") != "false");
    string inInput = RunAs(noDetail, "on raw:\n    l = new LoraLoader { model: CheckpointLoaderSimple.MODEL, clip: CheckpointLoaderSimple.CLIP, lora_name: model(\"add-detail\"), strength_model: 1.0, strength_clip: 1.0 }");
    Check("allowed: nor in a node input's list", inInput.Contains("no match") && !inInput.Contains("add-detail-xl"), inInput);
    string misspelled = RunAs(noDetail, "on raw:\n    l = new LoraLoader { model: CheckpointLoaderSimple.MODEL, clip: CheckpointLoaderSimple.CLIP, lora_name: \"detail/add-detail-xl.safetensor\", strength_model: 1.0, strength_clip: 1.0 }");
    Check("allowed: suggestions for a wrong choice don't name others", misspelled.Contains("not a valid choice") && !misspelled.Contains("detail\\add"), misspelled);
    string askLora = "param l = \"\" in LoraLoader.lora_name";
    Check("allowed: param in Node.input leaves them out", List([.. FlyPatch.FlyPatchAPI.ParamChoices(noDetail, askLora, MockInfo())["l"].Select(o => $"{o}")]) == "style.safetensors" && FlyPatch.FlyPatchAPI.ParamChoices(free, askLora, MockInfo())["l"].Count() == 2);
    string needsH3 = "require model_class \"minimax-h3\"";
    Check("allowed: the model class check doesn't tell about them", FlyPatch.FlyPatchAPI.ModelClassMismatch(noDetail, needsH3, "detail/flux") is null && FlyPatch.FlyPatchAPI.ModelClassMismatch(free, needsH3, "detail/flux") is not null);
    SwarmUI.Core.Program.T2IModelSets.Clear();
}

// ---- Dynamic dropdowns (ComfyUI's DynamicCombo) ----
{
    NodeDef dyn = MockInfo().Get("MinimaxH3LatentUpscaler3D");
    InputDef modeDef = dyn.Inputs["mode"];
    Check("dynamic combo: read as a dropdown of its choices", modeDef.Type == "COMBO" && !modeDef.IsLinkType && modeDef.Options.SequenceEqual(["scale by multiplier", "target dimensions", "megapixels"]) && $"{modeDef.Default}" == "scale by multiplier");
    Check("dynamic combo: sub-inputs named 'mode.x', tied to their choice, right after it",
        dyn.InputList.Select(i => i.Name).SequenceEqual(["latent", "model_name", "mode", "mode.scale", "mode.width", "mode.height", "mode.megapixels", "align", "device"])
        && dyn.Inputs["mode.width"].ParentInput == "mode" && dyn.Inputs["mode.width"].ParentChoice == "target dimensions" && dyn.Inputs["mode.width"].Type == "INT",
        string.Join(", ", dyn.InputList.Select(i => i.Name)));
    JObject Created(string source)
    {
        (WorkflowGenerator g, PatchRun run) = Run(source);
        return (JObject)g.Workflow[run.Created.Single()]["inputs"];
    }
    // The line the Diff dialog wrote in the reported case.
    JObject given = Created("x = new MinimaxH3LatentUpscaler3D {\n\tmodel_name: \"minimax_h3_latent_upscaler_3d_conv_v1_bf16.safetensors\",\n\tmode: \"scale by multiplier\",\n\t\"mode.scale\": 2,\n\tlatent: VAEDecode.samples,\n}");
    Check("dynamic combo: the diff's line works", $"{given["mode"]}" == "scale by multiplier" && $"{given["mode.scale"]}" == "2", given.ToString(Formatting.None));
    JObject defaults = Created("x = new MinimaxH3LatentUpscaler3D { latent: VAEDecode.samples }");
    Check("dynamic combo: default choice and its sub-input filled in", $"{defaults["mode"]}" == "scale by multiplier" && $"{defaults["mode.scale"]}" == "2" && defaults["mode.width"] is null, defaults.ToString(Formatting.None));
    JObject dims = Created("x = new MinimaxH3LatentUpscaler3D { latent: VAEDecode.samples, mode: \"target dimensions\", \"mode.width\": 1920 }");
    Check("dynamic combo: another choice gets its own sub-inputs only", $"{dims["mode.width"]}" == "1920" && $"{dims["mode.height"]}" == "704" && dims["mode.scale"] is null, dims.ToString(Formatting.None));
    string badChoice = Err("x = new MinimaxH3LatentUpscaler3D { latent: VAEDecode.samples, mode: \"twice as big\" }");
    Check("dynamic combo: unknown choice is an error listing the choices", badChoice is not null && badChoice.Contains("not a valid choice for input 'mode'"), badChoice);
    (WorkflowGenerator switchedG, PatchRun switchedRun) = Run("x = new MinimaxH3LatentUpscaler3D { latent: VAEDecode.samples }\nx.mode = \"megapixels\"");
    JObject switched = (JObject)switchedG.Workflow[switchedRun.Created.Single()]["inputs"];
    Check("dynamic combo: switching the choice later fills in its sub-inputs' defaults", switched["mode.megapixels"] is not null, switched.ToString(Formatting.None));
    // Several choices with a sub-input of the same name (SaveVideo's 'format.codec'), which is a dynamic dropdown itself.
    NodeDef saveDef = MockInfo().Get("SaveVideo");
    Check("dynamic combo: a shared sub-input name is merged by name", saveDef.Inputs["format.codec"].Options.SequenceEqual(["auto", "h264", "av1", "prores"]), string.Join(", ", saveDef.Inputs["format.codec"].Options));
    JObject Saved(string fields)
    {
        (WorkflowGenerator g, _) = Run($"x = new SaveVideo {{ video: new CreateVideo {{ images: VAEDecode }}, {fields} }}");
        return (JObject)g.Workflow.Properties().Single(p => $"{p.Value["class_type"]}" == "SaveVideo").Value["inputs"];
    }
    JObject av1 = Saved("format: \"mp4\", \"format.codec\": \"av1\"");
    Check("dynamic combo: a choice valid under the chosen option", $"{av1["format.codec"]}" == "av1", av1.ToString(Formatting.None));
    JObject reversed = Saved("\"format.codec.encoding.crf\": 30, \"format.codec.encoding\": \"re-encode\", \"format.codec\": \"av1\", format: \"mp4\"");
    Check("dynamic combo: in any order", $"{reversed["format.codec"]}" == "av1" && $"{reversed["format.codec.encoding.crf"]}" == "30", reversed.ToString(Formatting.None));
    JObject crf = Saved("format: \"mp4\", \"format.codec\": \"av1\", \"format.codec.encoding\": \"re-encode\"");
    Check("dynamic combo: nested defaults are the chosen branch's", $"{crf["format.codec.encoding.crf"]}" == "24", crf.ToString(Formatting.None));
    JObject onDefault = Saved("\"format.codec\": \"prores\"");
    Check("dynamic combo: the default choice counts", $"{onDefault["format"]}" == "auto" && $"{onDefault["format.codec"]}" == "prores", onDefault.ToString(Formatting.None));
    string wrongBranch = Err("x = new SaveVideo { video: new CreateVideo { images: VAEDecode }, format: \"mov\", \"format.codec\": \"av1\" }");
    Check("dynamic combo: another option's choice is an error", wrongBranch is not null && wrongBranch.Contains("not a valid choice for input 'format.codec'"), wrongBranch);
    (WorkflowGenerator setG, PatchRun setRun) = Run("x = new SaveVideo { video: new CreateVideo { images: VAEDecode }, format: \"mov\" }\nset x { \"format.codec\": \"av1\", format: \"mp4\" }");
    JObject setInputs = (JObject)setG.Workflow.Properties().Single(p => $"{p.Value["class_type"]}" == "SaveVideo").Value["inputs"];
    Check("dynamic combo: 'set' changes the dropdown before its sub-inputs", $"{setInputs["format"]}" == "mp4" && $"{setInputs["format.codec"]}" == "av1", setInputs.ToString(Formatting.None));
    (JObject, List<string>) Changed(string then)
    {
        (WorkflowGenerator g, PatchRun run) = Run($"x = new SaveVideo {{ video: new CreateVideo {{ images: VAEDecode }}, format: \"mp4\", \"format.codec\": \"av1\" }}\n{then}");
        return ((JObject)g.Workflow.Properties().Single(p => $"{p.Value["class_type"]}" == "SaveVideo").Value["inputs"], [.. run.Messages.Where(m => $"{m["kind"]}" == "warning").Select(m => $"{m["text"]}")]);
    }
    (JObject leftover, List<string> leftoverWarnings) = Changed("x.format = \"mov\"");
    Check("dynamic combo: a leftover value the new choice doesn't have goes back to its default, with a warning", $"{leftover["format.codec"]}" == "prores" && leftoverWarnings.Count == 1 && leftoverWarnings[0].Contains("was 'av1'"),
        leftover.ToString(Formatting.None) + string.Join(" | ", leftoverWarnings));
    (JObject changedBoth, List<string> bothWarnings) = Changed("x.format = \"mov\"\nx.\"format.codec\" = \"prores\"");
    Check("dynamic combo: changing the choice and its sub-input on separate lines doesn't warn", $"{changedBoth["format.codec"]}" == "prores" && bothWarnings.Count == 0, string.Join(" | ", bothWarnings));
    (JObject stillFits, List<string> fitsWarnings) = Changed("x.format = \"auto\"");
    Check("dynamic combo: a value the new choice also has stays", $"{stillFits["format.codec"]}" == "av1" && fitsWarnings.Count == 0, string.Join(" | ", fitsWarnings));
    // A saved (UI-format) workflow lists only the chosen option's sub-widgets, by position.
    JObject ui = JObject.Parse("""
    {"nodes": [{"id": 5, "type": "MinimaxH3LatentUpscaler3D", "mode": 0, "inputs": [],
        "widgets_values": ["minimax_h3_latent_upscaler_3d_conv_v1_bf16.safetensors", "target dimensions", 1920, 1080, 64, "cpu"]}], "links": []}
    """);
    JObject api = FlyPatch.Diff.WorkflowFormat.ToApi(ui, MockInfo(), [], out string uiFormat);
    JObject uiInputs = (JObject)api["5"]["inputs"];
    Check("dynamic combo: saved workflow widgets line up", uiFormat == "ui" && $"{uiInputs["mode"]}" == "target dimensions" && $"{uiInputs["mode.width"]}" == "1920" && $"{uiInputs["mode.height"]}" == "1080"
        && $"{uiInputs["align"]}" == "64" && $"{uiInputs["device"]}" == "cpu" && uiInputs["mode.scale"] is null, uiInputs.ToString(Formatting.None));

    // Growing lists (AUTOGROW): "images.image0", "images.image1", ...; the first is required.
    NodeDef batch = MockInfo().Get("BatchImagesNode");
    Check("autogrow: numbered inputs, first required", batch.Inputs.Count == 50 && !batch.Inputs.ContainsKey("images") && batch.Inputs["images.image0"].Required && !batch.Inputs["images.image1"].Required
        && batch.Inputs["images.image49"].Type == "IMAGE", string.Join(", ", batch.InputList.Take(3).Select(i => $"{i.Name}:{i.Type}:{i.Required}")));
    JObject batched = Created("x = new BatchImagesNode { \"images.image0\": VAEDecode, \"images.image1\": VAEDecode }");
    Check("autogrow: inputs connect", batched["images.image0"] is JArray && batched["images.image1"] is JArray, batched.ToString(Formatting.None));
    string batchMissing = Err("x = new BatchImagesNode { }");
    Check("autogrow: first input required", batchMissing is not null && batchMissing.Contains("missing required input 'images.image0'"), batchMissing);
    string batchWrongType = Err("x = new BatchImagesNode { \"images.image0\": SwarmKSampler }");
    Check("autogrow: inputs keep their type", batchWrongType is not null && batchWrongType.Contains("takes IMAGE"), batchWrongType);

    // Groups of rows (DYNAMICGROUP): "loras.0.lora_name", ...; the first row is required.
    NodeDef group = MockInfo().Get("LoadLoraModel");
    Check("dynamic group: rows of fields", group.Inputs.ContainsKey("loras.0.lora_name") && group.Inputs.ContainsKey("loras.19.enabled") && !group.Inputs.ContainsKey("loras.20.enabled")
        && group.Inputs["loras.0.strength"].Required && !group.Inputs["loras.1.strength"].Required && group.Inputs["loras.3.lora_name"].GroupRow);
    JObject lora = Created("x = new LoadLoraModel { model: CheckpointLoaderSimple, \"loras.0.lora_name\": \"detail.safetensors\", \"loras.0.strength\": 0.6 }");
    Check("dynamic group: row filled in", $"{lora["loras.0.lora_name"]}" == "detail.safetensors" && lora["loras.0.strength"]?.Value<double>() == 0.6 && lora["loras.0.enabled"]?.Type == JTokenType.Boolean && lora["loras.0.enabled"].Value<bool>() && lora["loras.1.lora_name"] is null, lora.ToString(Formatting.None));

    // Match types: inputs take the allowed types, the output is whatever came in.
    NodeDef sw = MockInfo().Get("ComfySwitchNode");
    Check("match type: allowed types and an any-type output", sw.Inputs["on_true"].Type == "IMAGE,MASK" && sw.Inputs["on_true"].IsLinkType && sw.OutputTypes[0] == "*");
    (WorkflowGenerator gs, PatchRun rs) = Run("x = new ComfySwitchNode { switch: true, on_false: VAEDecode, on_true: VAEDecode }\nSwarmSaveImageWS.images = x");
    Check("match type: connects, and its output feeds an IMAGE input", rs.Created.Count == 1 && $"{gs.Workflow["9"]["inputs"]["images"][0]}" == rs.Created.Single(), gs.Workflow["9"].ToString(Formatting.None));
    string switchWrong = Err("x = new ComfySwitchNode { on_false: SwarmKSampler, on_true: VAEDecode }");
    Check("match type: other types still refused", switchWrong is not null && switchWrong.Contains("takes IMAGE,MASK"), switchWrong);
}

// ---- Newer widget types and object values ----
{
    ObjectInfo winfo = MockInfo();
    InputDef crop = winfo.Get("ImageCropV2").Inputs["crop_region"];
    InputDef color = winfo.Get("PadImageNode").Inputs["padding_style.color"];
    InputDef rate = winfo.Get("LTXVEmptyLatentAudio").Inputs["frame_rate"];
    Check("widget types: take values and count as widgets", !crop.IsLinkType && crop.IsWidget && !color.IsLinkType && !rate.IsLinkType && winfo.Get("ImageCropV2").Inputs["image"].IsLinkType);
    JObject Made(string source)
    {
        (WorkflowGenerator g, PatchRun run) = Run(source);
        return (JObject)g.Workflow[run.Created.Single()]["inputs"];
    }
    JObject cropDefault = Made("x = new ImageCropV2 { image: VAEDecode }");
    Check("widget types: object default filled in", cropDefault["crop_region"] is JObject region && $"{region["width"]}" == "512", cropDefault.ToString(Formatting.None));
    JObject cropSet = Made("x = new ImageCropV2 { image: VAEDecode, crop_region: { x: 16, y: 32, width: 256, height: 128 } }");
    Check("object values: written as a JSON object", JToken.DeepEquals(cropSet["crop_region"], JObject.Parse("""{"x": 16, "y": 32, "width": 256, "height": 128}""")), cropSet.ToString(Formatting.None));
    JObject cropEdited = Made("x = new ImageCropV2 { image: VAEDecode }\nb = x.crop_region\nx.crop_region = { x: b.x + 8, y: b.y, width: b.width // 2, height: b.height }");
    Check("object values: read, keys used, written back", JToken.DeepEquals(cropEdited["crop_region"], JObject.Parse("""{"x": 8, "y": 0, "width": 256, "height": 512}""")), cropEdited.ToString(Formatting.None));
    Check("widget types: VIDEO_EDIT takes a value", !winfo.Get("VideoTrim").Inputs["trim"].IsLinkType && winfo.Get("VideoTrim").Inputs["trim"].Default is JObject);
    JObject nested = Made("x = new ImageCropV2 { image: VAEDecode, crop_region: { trim: { start_time: 1.5, duration: 2.0 }, list: [{ a: 1 }] } }");
    Check("object values: nested", JToken.DeepEquals(nested["crop_region"], JObject.Parse("""{"trim": {"start_time": 1.5, "duration": 2.0}, "list": [{"a": 1}]}""")), nested.ToString(Formatting.None));
    JObject padded = Made("x = new PadImageNode { image: VAEDecode, padding_style: \"color\", \"padding_style.color\": \"#ff0000\" }");
    Check("widget types: color value, inside a dynamic dropdown", $"{padded["padding_style.color"]}" == "#ff0000" && $"{padded["padding_style.feathering"]}" == "0", padded.ToString(Formatting.None));
    JObject audio = Made("x = new LTXVEmptyLatentAudio { audio_vae: CheckpointLoaderSimple.VAE, frame_rate: 24 }");
    Check("widget types: union widget takes a number", $"{audio["frame_rate"]}" == "24", audio.ToString(Formatting.None));
    JObject json = Made("x = new ImageCropV2 { image: VAEDecode, crop_region: {\"x\": 1, \"y\": 2, \"width\": 3, \"height\": 4} }");
    Check("object values: JSON syntax works too", $"{json["crop_region"]["height"]}" == "4", json.ToString(Formatting.None));
    string badKey = Err("x = new ImageCropV2 { image: VAEDecode }\nlog x.crop_region.depth");
    Check("object values: unknown key lists the keys", badKey is not null && badKey.Contains("no key 'depth'") && badKey.Contains("Keys: x, y, width, height"), badKey);
    string objectToLink = Err("x = new ImageCropV2 { image: { a: 1 } }");
    Check("object values: not accepted for a connection", objectToLink is not null && objectToLink.Contains("not a JSON object"), objectToLink);
    bool duplicateFails;
    try
    {
        Parser.ParseSource("x = { a: 1, a: 2 }");
        duplicateFails = false;
    }
    catch (FlyPatchException)
    {
        duplicateFails = true;
    }
    Check("object values: duplicate keys are a parse error", duplicateFails);
    (WorkflowGenerator ge, PatchRun re) = Run("e = {}\nlog e\nlog { a: 1, b: [1, 2], c: { d: \"x\" }, e: null } == { a: 1, b: [1, 2], c: { d: \"x\" }, e: null }");
    string logged = string.Join(" | ", re.Messages.Where(m => $"{m["kind"]}" == "log").Select(m => $"{m["text"]}"));
    Check("object values: empty object, display and equality", logged == "{} | true", logged);
    // The Diff dialog writes object values as literals that read back the same.
    JToken original = JObject.Parse("""{"trim": {"start_time": 1.5, "duration": 2}, "list": [{"x": 1}], "mode.scale": 2, "flag": true, "none": null}""");
    string literal = FlyPatch.Diff.WorkflowDiff.Literal(original);
    (WorkflowGenerator gl, PatchRun rl) = Run($"x = new ImageCropV2 {{ image: VAEDecode, crop_region: {literal} }}");
    JToken readBack = gl.Workflow[rl.Created.Single()]["inputs"]["crop_region"];
    Check("diff: object literal round trip", literal is not null && JToken.DeepEquals(readBack, original), $"{literal} -> {readBack?.ToString(Formatting.None)}");
    // Saved (UI-format) workflows: socketless widgets have a widgets_values slot.
    JObject ui = JObject.Parse("""
    {"nodes": [{"id": 3, "type": "PadImageNode", "mode": 0, "inputs": [], "widgets_values": ["color", "#00ff00", 4]},
               {"id": 4, "type": "ImageCropV2", "mode": 0, "inputs": [], "widgets_values": [{"x": 1, "y": 2, "width": 30, "height": 40}]}], "links": []}
    """);
    JObject api = FlyPatch.Diff.WorkflowFormat.ToApi(ui, MockInfo(), [], out _);
    Check("widget types: saved workflow widgets line up", $"{api["3"]["inputs"]["padding_style.color"]}" == "#00ff00" && $"{api["3"]["inputs"]["padding_style.feathering"]}" == "4"
        && $"{api["4"]["inputs"]["crop_region"]["width"]}" == "30", api.ToString(Formatting.None));
}

// ---- Prompt tags: settings and labels ----
{
    Dictionary<string, string> settings = FlyPatch.FlyPatchPromptTags.ParseSettings(" amount = 0.8, method=lanczos,,oops ", out List<string> bad);
    Check("tag settings: parsed", settings is not null && settings["amount"] == "0.8" && settings["method"] == "lanczos" && settings.Count == 2, string.Join(";", settings?.Select(p => $"{p.Key}={p.Value}") ?? []));
    Check("tag settings: bad entries reported", bad.Count == 1 && bad[0] == "oops", string.Join(";", bad));
    Check("tag settings: none", FlyPatch.FlyPatchPromptTags.ParseSettings("  ", out _) is null && FlyPatch.FlyPatchPromptTags.ParseSettings(null, out _) is null);
    Dictionary<string, string> quoted = FlyPatch.FlyPatchPromptTags.ParseSettings("label=\"a, \\\"b\\\"\", other='x y ', last=plain text", out List<string> quotedBad);
    Check("settings: quoted values keep commas, escapes and spaces", quoted["label"] == "a, \"b\"" && quoted["other"] == "x y " && quoted["last"] == "plain text" && quotedBad.Count == 0,
        string.Join(";", quoted.Select(p => $"{p.Key}=[{p.Value}]")));
    // A preset's '{value} upscale=2' joins the current settings with a space: the later one wins.
    Dictionary<string, string> joined = FlyPatch.FlyPatchPromptTags.ParseSettings("upscale=1.5, mode=fast upscale=2\nextra = 3", out _);
    Check("settings: joined with a space or new line, later wins", joined["upscale"] == "2" && joined["mode"] == "fast" && joined["extra"] == "3" && joined.Count == 3,
        string.Join(";", joined.Select(p => $"{p.Key}=[{p.Value}]")));
    Dictionary<string, string> empty = FlyPatch.FlyPatchPromptTags.ParseSettings("a= b=2, c=", out _);
    Check("settings: empty values", empty["a"] == "" && empty["b"] == "2" && empty["c"] == "", string.Join(";", empty.Select(p => $"{p.Key}=[{p.Value}]")));
    string paramScript = "param amount = 0.5 between 0 and 1\nparam steps = 2 between 1 and 10\nparam method = \"lanczos\" in [\"lanczos\", \"bilinear\"]\nparam tiled = false\nlog str(amount) + \"/\" + str(steps) + \"/\" + method + \"/\" + str(tiled)";
    PatchRun SettingsRun(Dictionary<string, string> values, out string logged)
    {
        WorkflowGenerator gs = new() { Workflow = BaseWorkflow() };
        PatchRun rs = new(gs, Parser.ParseSource(paramScript)) { Info = MockInfo(), IsPreview = true, Label = "'demo' (from the prompt)", Settings = values };
        rs.Plan();
        rs.RunHook(HookKind.Raw);
        logged = rs.Messages.Where(m => $"{m["kind"]}" == "log").Select(m => $"{m["text"]}").FirstOrDefault();
        return rs;
    }
    SettingsRun(null, out string defaults);
    Check("tag settings: defaults without settings", defaults == "0.5/2/lanczos/false", defaults);
    PatchRun applied = SettingsRun(new() { ["amount"] = "0.8", ["steps"] = "7", ["method"] = "bilinear", ["tiled"] = "True", ["nope"] = "1" }, out string changed);
    Check("tag settings: applied with their types", changed == "0.8/7/bilinear/true", changed);
    Check("tag settings: unknown name warned with the label", applied.Messages.Any(m => $"{m["kind"]}" == "warning" && $"{m["text"]}".Contains("'nope'")));
    string SettingsError(Dictionary<string, string> values)
    {
        try
        {
            SettingsRun(values, out _);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }
    string outOfRange = SettingsError(new() { ["amount"] = "2" });
    Check("tag settings: out of range is an error naming the script and line", outOfRange is not null && outOfRange.StartsWith("FlyPatch 'demo' (from the prompt) line 1:") && outOfRange.Contains("between 0 and 1"), outOfRange);
    Check("tag settings: bad choice is an error", SettingsError(new() { ["method"] = "nearest" })?.Contains("must be one of") == true);
    Check("tag settings: non-number is an error", SettingsError(new() { ["steps"] = "many" })?.Contains("needs a number") == true);
    ParamStmt labelled = (ParamStmt)Parser.ParseSource("param strength = 0.4 between 0 and 1 as \"Sharpen strength\"   # How strong\nparam method = \"a\" in [\"a\", \"b\"] as 'Method'").Statements[0];
    Check("param label: parsed after the range", labelled.Label == "Sharpen strength" && labelled.Min.AsDouble == 0 && labelled.Max.AsDouble == 1, labelled.Label);
    WorkflowGenerator gLabel = new() { Workflow = BaseWorkflow() };
    PatchRun runLabel = new(gLabel, Parser.ParseSource("param strength = 0.4 between 0 and 1 as \"Sharpen strength\"\nlog str(strength)")) { Info = MockInfo(), IsPreview = true, Settings = new() { ["strength"] = "0.9" } };
    runLabel.Plan();
    runLabel.RunHook(HookKind.Raw);
    Check("param label: settings still use the name", runLabel.Messages.Any(m => $"{m["text"]}" == "0.9"));
    bool labelFails;
    try
    {
        Parser.ParseSource("param strength = 0.4 as strength_label");
        labelFails = false;
    }
    catch (FlyPatchException)
    {
        labelFails = true;
    }
    Check("param label: must be a quoted string", labelFails);
    string parseError = null;
    try
    {
        ScriptCache.Get("on model\n", "'broken' (from the prompt)");
    }
    catch (Exception ex)
    {
        parseError = ex.Message;
    }
    Check("tag scripts: parse errors name the script", parseError is not null && parseError.StartsWith("FlyPatch 'broken' (from the prompt) line 1"), parseError);
}

{
    JObject wf = new() { ["5"] = new JObject { ["class_type"] = "SwarmLoadImageB64", ["inputs"] = new JObject { ["image_base64"] = new string('Q', 3_000_000), ["prompt"] = string.Join(" ", Enumerable.Repeat("word", 1000)) } } };
    JObject stripped = (JObject)FlyPatch.FlyPatchAPI.StripLargeStrings(wf);
    string b64 = $"{stripped["5"]["inputs"]["image_base64"]}";
    Check("strip: base64 replaced", b64.StartsWith("<base64 data, 2.9 MB"), b64);
    Check("strip: long prompt kept", $"{stripped["5"]["inputs"]["prompt"]}".Length == 4999);
    Check("strip: original untouched", $"{wf["5"]["inputs"]["image_base64"]}".Length == 3_000_000);
}

{
    (WorkflowGenerator g, PatchRun run) = Run("""
extra = new VAEDecode { samples: id(10).0, vae: id(4).2 }
for dec in VAEDecode:
    tiled = new VAEDecodeTiled { samples: dec.samples, vae: dec.vae }
splice after id(8):
    sh = new ImageSharpen { image: $in }
on raw:
    x = id(9)
""");
    JObject names = FlyPatch.FlyPatchAPI.NodeMapJson(run.NodeLabels, g.Workflow);
    string Labels(string id) => names[id] is JArray a ? string.Join(" | ", a.Select(t => $"{t}")) : "";
    string extraId = g.Workflow.Properties().First(p => $"{p.Value["class_type"]}" == "VAEDecode" && p.Name != "8").Name;
    List<string> tiledIds = [.. g.Workflow.Properties().Where(p => $"{p.Value["class_type"]}" == "VAEDecodeTiled").Select(p => p.Name)];
    string sharpId = g.Workflow.Properties().First(p => $"{p.Value["class_type"]}" == "ImageSharpen").Name;
    Check("names: loop var on original decode", Labels("8") == "for dec", Labels("8"));
    Check("names: top-level name + loop var", Labels(extraId) == "extra = | for dec", Labels(extraId));
    Check("names: both tiled nodes labeled in loop", tiledIds.Count == 2 && tiledIds.All(t => Labels(t) == "for dec: tiled ="), string.Join(";", tiledIds.Select(Labels)));
    Check("names: splice context", Labels(sharpId) == "splice: sh =", Labels(sharpId));
    Check("names: on block context", Labels("9") == "on raw: x =", Labels("9"));
}

{
    WorkflowGenerator g = new() { Workflow = BaseWorkflow() };
    g.CurrentVae = new WGNodeData(["4", 2], g, WGNodeData.DT_VAE, null);
    g.CurrentMedia = new WGNodeData(["8", 0], g, WGNodeData.DT_IMAGE, null);
    g.FinalLoadedModel = (SwarmUI.Text2Image.T2IModel)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SwarmUI.Text2Image.T2IModel));
    PatchRun run = new(g, Parser.ParseSource("on final_image:\n    save @image as \"before\"\n    @image = new ImageScaleBy { image: @image, upscale_method: \"lanczos\", scale_by: 0.5 }")) { Info = MockInfo(), IsPreview = true };
    run.Plan();
    run.RunHook(HookKind.FinalImage);
    List<string> saves = [.. g.Workflow.Properties().Where(p => $"{p.Value["class_type"]}".StartsWith("Save") || $"{p.Value["class_type"]}".StartsWith("SwarmSave")).Select(p => p.Name)];
    string extra = saves.FirstOrDefault(s => s != "9");
    Check("save: extra save node is separate from #9", extra is not null && Link(In(g, extra, "images")) == "8:0", string.Join(",", saves));
    Check("save: #9 not marked as created", !run.Created.Contains("9"));
    Check("save: extra save node marked as created", extra is not null && run.Created.Contains(extra));
    JObject saveNames = FlyPatch.FlyPatchAPI.NodeMapJson(run.NodeLabels, g.Workflow);
    string saveLabel = extra is not null && saveNames[extra] is JArray sl ? string.Join("|", sl) : "";
    Check("save: label shown on the save node", saveLabel == "on final_image: save \"before\"", saveLabel);
}

{
    (WorkflowGenerator g, _) = Run("SwarmKSampler.cfg = 2.5\nSwarmKSampler.model_negative = id(4).0\nSwarmKSampler.model_negative = null\nset SwarmKSampler { steps: 12 }");
    Check("assign: single input", In(g, "10", "cfg").Value<double>() == 2.5);
    Check("assign: null removes input", In(g, "10", "model_negative") is null);
    Check("assign: set block still works", In(g, "10", "steps").Value<long>() == 12);
    string e1 = Err("set SwarmKSampler.cfg = 3");
    Check("assign: 'set X.y =' explains the syntax", e1 is not null && e1.Contains("'set Node { a: 1, b: 2 }'") && e1.Contains("'Node.cfg = value'"), e1);
    string e2 = Err("SwarmKSampler.0 = 3");
    Check("assign: output can't be assigned", e2 is not null && e2.Contains("can be assigned"), e2);
    string e3 = Err("x = 1\nx + 1 = 3");
    Check("assign: expression can't be assigned", e3 is not null && e3.Contains("can be assigned"), e3);
}

{
    (WorkflowGenerator g1, _) = Run("splice VAEDecode:\n    new ImageSharpen { image: $in }");
    string s1 = Link(In(g1, "9", "images")).Split(':')[0];
    Check("splice auto: bare node goes after", $"{g1.Workflow[s1]["class_type"]}" == "ImageSharpen" && Link(In(g1, s1, "image")) == "8:0");
    (WorkflowGenerator g2, _) = Run("splice VAEDecode.IMAGE:\n    new ImageSharpen { image: $prev }");
    string s2 = Link(In(g2, "9", "images")).Split(':')[0];
    Check("splice auto: output goes after ($prev on first line = $in)", $"{g2.Workflow[s2]["class_type"]}" == "ImageSharpen" && Link(In(g2, s2, "image")) == "8:0");
    (WorkflowGenerator g3, _) = Run("splice SwarmKSampler.model:\n    new FreeU_V2 { model: $in }");
    string s3 = Link(In(g3, "10", "model")).Split(':')[0];
    Check("splice auto: input goes before", $"{g3.Workflow[s3]["class_type"]}" == "FreeU_V2" && Link(In(g3, s3, "model")) == "4:0");
    string ambiguous = Err("x = new VAEDecodeTiled { samples: id(10).0, vae: id(4).2 }\nsplice x.samples:\n    $in");
    Check("splice auto: plain input name works", ambiguous is null, ambiguous);
    (WorkflowGenerator g4, _) = Run("splice VAEDecode:\n    new ImageSharpen { image: $in }\nbypass ImageSharpen.image");
    Check("bypass X.input", Link(In(g4, "9", "images")) == "8:0" && !g4.Workflow.Properties().Any(p => $"{p.Value["class_type"]}" == "ImageSharpen"));
    (WorkflowGenerator g5, PatchRun r5) = Run("log VAEDecode\nlog *\nlog \"text\"");
    // Plain text logs run in the plan pass; node logs wait for the graph, so they come later.
    List<string> kinds = [.. r5.Messages.Select(m => $"{m["kind"]}")];
    List<string> jsons = [.. r5.Messages.Where(m => $"{m["kind"]}" == "dump").Select(m => $"{m["text"]}")];
    Check("log: nodes as JSON, * for all, text as text", kinds.SequenceEqual(["log", "dump", "dump"]) && jsons[0].Contains("VAEDecode") && !jsons[0].Contains("SwarmSaveImageWS") && jsons[1].Contains("SwarmSaveImageWS"), string.Join(",", kinds));
}

{
    (WorkflowGenerator g, PatchRun run) = Run("on model:\n    @model = new FreeU_V2 { model: @model }", HookKind.Model, HookKind.PreSample, HookKind.Raw);
    JObject markers = FlyPatch.FlyPatchAPI.NodeMapJson(run.HookMarkers, g.Workflow);
    string M(string id) => markers[id] is JArray a ? string.Join(",", a.Select(m => $"{m["hook"]}:{m["slot"]}:{m["output"]}")) : "";
    string freeu = g.Workflow.Properties().First(p => $"{p.Value["class_type"]}" == "FreeU_V2").Name;
    Check("markers: loader has model/clip/vae at 'on model'", M("4") == "model:model:0,model:clip:1,model:vae:2", M("4"));
    Check("markers: patched @model is what pre_sample sees", M(freeu) == "pre_sample:model:0", M(freeu));
    Check("markers: prompts at pre_sample", M("6") == "pre_sample:positive:0" && M("7") == "pre_sample:negative:0", M("6") + " / " + M("7"));
    // Without a patch, several hooks point at the same outputs: only the earliest hook is kept ('on model' wins over the base every_model).
    WorkflowGenerator gd = new() { Workflow = BaseWorkflow() };
    gd.CurrentModel = new WGNodeData(["4", 0], gd, WGNodeData.DT_MODEL, null);
    gd.CurrentTextEnc = new WGNodeData(["4", 1], gd, WGNodeData.DT_TEXTENC, null);
    gd.CurrentVae = new WGNodeData(["4", 2], gd, WGNodeData.DT_VAE, null);
    gd.LoadingModel = ["4", 0];
    gd.LoadingClip = ["4", 1];
    gd.LoadingVAE = ["4", 2];
    gd.LoadingModelType = "base";
    PatchRun rd = new(gd, Parser.ParseSource("")) { Info = MockInfo(), IsPreview = true };
    rd.Plan();
    rd.RunHook(HookKind.EveryModel);
    rd.RunHook(HookKind.Model);
    gd.FinalPrompt = ["6", 0];
    gd.FinalNegativePrompt = ["7", 0];
    gd.CurrentMedia = new WGNodeData(["5", 0], gd, WGNodeData.DT_LATENT_IMAGE, null);
    rd.RunHook(HookKind.PreSample);
    gd.CurrentMedia = new WGNodeData(["10", 0], gd, WGNodeData.DT_LATENT_IMAGE, null);
    rd.RunHook(HookKind.PostSample);
    rd.RunHook(HookKind.PreDecode);
    gd.LoadingModelType = "refiner";
    rd.RunHook(HookKind.EveryModel);
    JObject md = FlyPatch.FlyPatchAPI.NodeMapJson(rd.HookMarkers, gd.Workflow);
    string MD(string id) => md[id] is JArray a ? string.Join(",", a.Select(m => $"{m["hook"]}:{m["slot"]}:{m["output"]}")) : "";
    Check("markers dedupe: loader only has 'on model'", MD("4") == "model:model:0,model:clip:1,model:vae:2", MD("4"));
    Check("markers dedupe: sampler latent only at post_sample", MD("10") == "post_sample:latent:0", MD("10"));
    Check("markers dedupe: other pre_sample slots kept", MD("6") == "pre_sample:positive:0" && MD("5") == "pre_sample:latent:0", MD("6") + " / " + MD("5"));
    // A patch-less run is created in preview capture mode, so the original view gets markers too.
    WorkflowGenerator g2 = new() { Workflow = BaseWorkflow() };
    List<PatchRun> captured = [];
    FlyPatch.FlyPatchExtension.ScriptOverride.Value = "";
    FlyPatch.FlyPatchExtension.Capture.Value = captured;
    FlyPatch.FlyPatchExtension.RunPlan(g2);
    FlyPatch.FlyPatchExtension.Capture.Value = null;
    List<PatchRun> notCaptured = [];
    WorkflowGenerator g3 = new() { Workflow = BaseWorkflow() };
    FlyPatch.FlyPatchExtension.RunPlan(g3);
    FlyPatch.FlyPatchExtension.ScriptOverride.Value = null;
    Check("markers: empty script still gets a run while previewing", captured.Count == 1);
    Check("markers: empty script gets no run in real generations", !FlyPatch.FlyPatchExtension.Runs.TryGetValue(g3, out _));
}

// ---- Real generations skip the editor-only data ----
{
    WorkflowGenerator gr = new() { Workflow = BaseWorkflow() };
    gr.CurrentModel = new WGNodeData(["4", 0], gr, WGNodeData.DT_MODEL, null);
    PatchRun rr = new(gr, Parser.ParseSource("SwarmKSampler.cfg = 3\nsplice after VAEDecode:\n    sharp = new ImageSharpen { image: $in }\nlog \"hi\"\nlog VAEDecode\nremove SwarmSaveImageWS")) { Info = MockInfo() };
    rr.Plan();
    rr.RunHook(HookKind.Raw);
    rr.Validate();
    Check("real run: patch still applied", $"{gr.Workflow["10"]["inputs"]["cfg"]}" == "3" && rr.Created.Count == 1 && !gr.Workflow.ContainsKey("9"));
    Check("real run: no editor-only data", rr.LineAffected.Count == 0 && rr.LineReferenced.Count == 0 && rr.NodeLabels.Count == 0 && rr.Spans.Count == 0
        && rr.HookMarkers.Count == 0 && rr.ChangedInputs.Count == 0 && rr.RewiredInputs.Count == 0 && rr.RemovedNodes.Count == 0 && rr.Messages.Count == 0 && rr.ContextStack.Count == 0);
}

// ---- At the end ('on raw'), bypass only changes the workflow: no Swarm step comes after to use Swarm's data ----
{
    // Nodes only Swarm's data points at (the model being loaded, the mask).
    WorkflowGenerator gb = new() { Workflow = BaseWorkflow() };
    gb.Workflow["11"] = JObject.Parse("""{"class_type": "FreeU_V2", "inputs": {"model": ["4", 0], "b1": 1.3, "b2": 1.4, "s1": 0.9, "s2": 0.2}}""");
    gb.Workflow["12"] = JObject.Parse("""{"class_type": "ImageSharpen", "inputs": {"image": ["8", 0]}}""");
    gb.LoadingModel = ["11", 0];
    gb.FinalMask = ["12", 0];
    PatchRun rb = new(gb, Parser.ParseSource("bypass FreeU_V2\nbypass ImageSharpen")) { Info = MockInfo() };
    rb.Plan();
    rb.RunHook(HookKind.Raw);
    Check("raw bypass: the nodes are gone", !gb.Workflow.ContainsKey("11") && !gb.Workflow.ContainsKey("12"));
    Check("raw bypass: Swarm's data is left as it was", Link(gb.LoadingModel) == "11:0" && Link(gb.FinalMask) == "12:0", $"{gb.LoadingModel} {gb.FinalMask}");
}

// ---- Removing and bypassing while Swarm is still building ----
{
    // Swarm's chain: loader #4 -> LoRA #20 -> the sampler, with what Swarm remembers to reuse (which FlyPatch must leave alone).
    (WorkflowGenerator, PatchRun, string) LaterRun(string source, Action<WorkflowGenerator> setup = null, HookKind hook = HookKind.Image)
    {
        WorkflowGenerator g = new() { Workflow = BaseWorkflow() };
        g.Workflow["20"] = JObject.Parse("""{"class_type": "LoraLoader", "inputs": {"model": ["4", 0], "clip": ["4", 1], "lora_name": "style.safetensors", "strength_model": 1, "strength_clip": 1}}""");
        g.Workflow["10"]["inputs"]["model"] = new JArray("20", 0);
        g.CurrentModel = new WGNodeData(["4", 0], g, WGNodeData.DT_MODEL, null);
        g.CurrentVae = new WGNodeData(["4", 2], g, WGNodeData.DT_VAE, null);
        g.CurrentMedia = new WGNodeData(["8", 0], g, WGNodeData.DT_IMAGE, null);
        g.NodeHelpers["modelloader_x.safetensors_Base"] = "20:0:20:1:4:2";
        g.NodeHelpers["modelloader_y.safetensors_Refiner"] = "4:0:::4:2";
        g.NodeHelpers["some-extension"] = "20";
        setup?.Invoke(g);
        PatchRun run = new(g, Parser.ParseSource(source)) { Info = MockInfo(), IsPreview = true };
        run.Plan();
        try
        {
            run.RunHook(hook);
            return (g, run, null);
        }
        catch (Exception ex)
        {
            return (g, run, ex.Message);
        }
    }
    (WorkflowGenerator, string) Later(string source, Action<WorkflowGenerator> setup = null, HookKind hook = HookKind.Image)
    {
        (WorkflowGenerator g, _, string error) = LaterRun(source, setup, hook);
        return (g, error);
    }
    bool CacheUntouched(WorkflowGenerator g) => g.NodeHelpers.Count == 3 && g.NodeHelpers["modelloader_x.safetensors_Base"] == "20:0:20:1:4:2"
        && g.NodeHelpers["modelloader_y.safetensors_Refiner"] == "4:0:::4:2" && g.NodeHelpers["some-extension"] == "20";
    // Swarm's nodes: not while it builds, as it may reuse them in later steps.
    (WorkflowGenerator gk, string swarmBypass) = Later("on image:\n    bypass LoraLoader");
    Check("building: Swarm's nodes can't be bypassed", swarmBypass is not null && swarmBypass.Contains("made with 'new'") && gk.Workflow.ContainsKey("20") && CacheUntouched(gk), swarmBypass);
    (WorkflowGenerator gr, string swarmRemove) = Later("on every_model:\n    reroute LoraLoader.MODEL -> CheckpointLoaderSimple.MODEL\n    remove LoraLoader", null, HookKind.EveryModel);
    Check("building: Swarm's nodes can't be removed", swarmRemove is not null && swarmRemove.Contains("'on every_model'") && gr.Workflow.ContainsKey("20") && CacheUntouched(gr), swarmRemove);
    // Nodes made with Swarm's own CreateNode (as for the decode when reading '@image' of a latent) count as Swarm's: it remembers them too.
    (_, string madeForScript) = Later("on image:\n    remove ImageSharpen", g => g.CreateNode("ImageSharpen", new JObject() { ["image"] = new JArray("8", 0) }));
    Check("building: nodes Swarm made for the script can't be removed", madeForScript is not null && madeForScript.Contains("made with 'new'"), madeForScript);
    // The script's own nodes can, and nothing Swarm remembers changes.
    (WorkflowGenerator go, string ownBypass) = Later("on image:\n    sharp = new ImageSharpen { image: @image }\n    extra = new ImageSharpen { image: sharp }\n    bypass sharp\n    remove extra");
    Check("building: the script's own nodes can be bypassed and removed", ownBypass is null && Link(go.CurrentMedia.Path) == "8:0"
        && !go.Workflow.Properties().Any(p => $"{p.Value["class_type"]}" == "ImageSharpen") && CacheUntouched(go), ownBypass);
    // Not once the script gave one to Swarm through a slot: Swarm, or another extension, may keep a link to it for later steps.
    (WorkflowGenerator gh, string givenBypass) = Later("on image:\n    sharp = new ImageSharpen { image: @image }\n    @image = sharp\n    bypass sharp");
    Check("building: a node given to Swarm through a slot can't be bypassed", givenBypass is not null && givenBypass.Contains("gave it to Swarm through a slot")
        && gh.Workflow.Properties().Any(p => $"{p.Value["class_type"]}" == "ImageSharpen") && CacheUntouched(gh), givenBypass);
    (_, string spliceGiven) = Later("on image:\n    splice after @image:\n        new ImageSharpen { image: $in }\n    remove ImageSharpen(new)");
    Check("building: the end of a 'splice after @slot' is given to Swarm too", spliceGiven is not null && spliceGiven.Contains("gave it to Swarm through a slot"), spliceGiven);
    // At the end, anything can: no Swarm step comes after.
    (WorkflowGenerator gd, string rawRemove) = Later("on raw:\n    bypass LoraLoader\n    remove SwarmSaveImageWS", null, HookKind.Raw);
    Check("building: Swarm's nodes can be bypassed and removed at the end", rawRemove is null && !gd.Workflow.ContainsKey("20") && Link(In(gd, "10", "model")) == "4:0"
        && !gd.Workflow.ContainsKey("9") && CacheUntouched(gd), rawRemove);
    // Audio attached to the video.
    void WithAudio(WorkflowGenerator g)
    {
        g.Workflow["31"] = JObject.Parse("""{"class_type": "EmptyLatentImage", "inputs": {"width": 8, "height": 8, "batch_size": 1}}""");
        g.CurrentMedia = new WGNodeData(["8", 0], g, WGNodeData.DT_VIDEO, null) { AttachedAudio = new WGNodeData(["31", 0], g, WGNodeData.DT_LATENT_AUDIO, null) };
    }
    (WorkflowGenerator gv, string audioByNode) = Later("on image:\n    reroute id(31).LATENT -> id(5).LATENT", WithAudio);
    Check("building: rerouting what a slot holds without naming the slot is an error", audioByNode is not null && audioByNode.Contains("Swarm's current '@audio'")
        && Link(gv.CurrentMedia.AttachedAudio.Path) == "31:0", audioByNode);
    (WorkflowGenerator gu, string audioReroute) = Later("on image:\n    reroute @audio -> id(5).LATENT", WithAudio);
    Check("building: a slot can't be rerouted, it's written", audioReroute is not null && audioReroute.Contains("write '@audio = ...'") && Link(gu.CurrentMedia.AttachedAudio.Path) == "31:0", audioReroute);
    (_, string audioRemove) = Later("on image:\n    silence = new EmptyLatentImage { width: 8, height: 8 }\n    @audio = silence\n    remove silence", WithAudio);
    Check("building: the script's own node can't be removed once it's the attached audio", audioRemove is not null && audioRemove.Contains("gave it to Swarm through a slot"), audioRemove);
    (WorkflowGenerator gx, string audioRaw) = Later("on raw:\n    remove id(31)", WithAudio, HookKind.Raw);
    Check("building: at the end it can be", audioRaw is null && !gx.Workflow.ContainsKey("31"), audioRaw);
    // The mask crop, which Swarm keeps by node ID and puts back over the image after the sampler. It isn't a slot, so no statement moves it:
    // a reroute of its output changes the links, and Swarm's later steps still use its own node.
    void WithCrop(WorkflowGenerator g)
    {
        g.Workflow["32"] = JObject.Parse("""{"class_type": "ImageSharpen", "inputs": {"image": ["8", 0], "sharpen_radius": 1, "sigma": 1.0, "alpha": 1.0}}""");
        g.MaskShrunkInfo = new("5", "32", "10", "8");
    }
    const string CropToOwn = "on pre_sample:\n    sharp = new ImageSharpen { image: id(8) }\n    reroute id(32).IMAGE -> sharp\n";
    (WorkflowGenerator gq, string cropBypass) = Later(CropToOwn + "    bypass sharp", WithCrop, HookKind.PreSample);
    (WorkflowGenerator gc, string cropRemove) = Later(CropToOwn + "    remove sharp", WithCrop, HookKind.PreSample);
    Check("building: Swarm's mask crop stays as Swarm made it", cropBypass is null && cropRemove is null && gq.MaskShrunkInfo == new WorkflowGenerator.ImageMaskCropData("5", "32", "10", "8")
        && gc.MaskShrunkInfo == gq.MaskShrunkInfo && gq.Workflow.ContainsKey("32"), $"{cropBypass} {cropRemove} {gq.MaskShrunkInfo}");
    // Writing a slot is the one way to change Swarm's current data. 'splice after @slot' is such a write: the chain builds on the slot's
    // value and its end goes in the slot, while nodes already using the old value (here the save) keep it.
    (WorkflowGenerator gs, string slotSplice) = Later("on image:\n    splice after @image:\n        new ImageSharpen { image: $in }");
    string spliced = $"{gs.CurrentMedia.Path[0]}";
    Check("slots: 'splice after @image' puts the chain's end in the slot, and leaves earlier users", slotSplice is null && $"{gs.Workflow[spliced]?["class_type"]}" == "ImageSharpen"
        && Link(In(gs, "9", "images")) == "8:0" && Link(In(gs, spliced, "image")) == "8:0", slotSplice);
    (_, string slotReroute) = Later("on image:\n    sharp = new ImageSharpen { image: @image }\n    reroute @image -> sharp");
    Check("slots: 'reroute @image' is an error pointing to '@image ='", slotReroute is not null && slotReroute.Contains("write '@image = ...'"), slotReroute);
    // Two model loads sharing Swarm's LoRA node (as the refiner's load of the base model does): each gets its own patch, once.
    WorkflowGenerator gm = new() { Workflow = BaseWorkflow() };
    gm.Workflow["20"] = JObject.Parse("""{"class_type": "LoraLoader", "inputs": {"model": ["4", 0], "clip": ["4", 1], "lora_name": "style.safetensors", "strength_model": 1, "strength_clip": 1}}""");
    PatchRun rm = new(gm, Parser.ParseSource("on every_model:\n    splice after @model:\n        new FreeU_V2 { model: $in }")) { Info = MockInfo(), IsPreview = true };
    rm.Plan();
    gm.LoadingModel = ["20", 0];
    rm.RunHook(HookKind.EveryModel);
    string firstPatch = $"{gm.LoadingModel[0]}";
    gm.LoadingModel = ["20", 0];
    rm.RunHook(HookKind.EveryModel);
    string secondPatch = $"{gm.LoadingModel[0]}";
    Check("slots: two loads sharing a LoRA node get one patch each", firstPatch != secondPatch && firstPatch != "20" && Link(In(gm, firstPatch, "model")) == "20:0"
        && Link(In(gm, secondPatch, "model")) == "20:0", gm.Workflow.ToString(Formatting.None));
    (WorkflowGenerator gx2, string nodeSplice) = Later("on image:\n    splice after VAEDecode[last]:\n        new ImageSharpen { image: $in }");
    Check("slots: splicing after what a slot holds, without naming it, is an error", nodeSplice is not null && nodeSplice.Contains("Swarm's current '@image'") && nodeSplice.Contains("splice after @image")
        && Link(In(gx2, "9", "images")) == "8:0" && Link(gx2.CurrentMedia.Path) == "8:0", nodeSplice);
    (_, string notWritable) = Later("on image:\n    splice after @model:\n        new FreeU_V2 { model: $in }");
    Check("slots: naming a slot the hook can't write is an error", notWritable is not null && notWritable.Contains("'@model' can't be written in 'on image'"), notWritable);
    // A slot the hook can't write: the links move, with a warning that Swarm keeps its own.
    void WithInitImage(WorkflowGenerator g)
    {
        g.Workflow["33"] = JObject.Parse("""{"class_type": "ImageSharpen", "inputs": {"image": ["8", 0], "sharpen_radius": 1, "sigma": 1.0, "alpha": 1.0}}""");
        g.BasicInputImage = new WGNodeData(["33", 0], g, WGNodeData.DT_IMAGE, null);
    }
    (WorkflowGenerator gi, PatchRun ri, string initError) = LaterRun("on pre_sample:\n    x = new ImageSharpen { image: id(33) }\n    reroute id(33).IMAGE -> x", WithInitImage, HookKind.PreSample);
    Check("slots: rerouting what a read-only slot holds warns", initError is null && ri.Messages.Any(m => $"{m["kind"]}" == "warning" && $"{m["text"]}".Contains("'@init_image'"))
        && Link(gi.BasicInputImage.Path) == "33:0", initError ?? string.Join(" | ", ri.Messages.Select(m => $"{m["text"]}")));
    // The 'in' filter: the nodes a value is built from, at any depth, itself included.
    (_, PatchRun rin, string inError) = LaterRun("on pre_sample:\n    log count(CheckpointLoaderSimple(in @model))\n    log count(LoraLoader(in @model))\n    log count(LoraLoader(in SwarmKSampler))\n"
        + "    log count(VAEDecode(in SwarmKSampler))\n    log count(SwarmKSampler(in SwarmKSampler))\n    ckpt_name = SwarmKSampler\n    log count(CheckpointLoaderSimple(in ckpt_name))", null, HookKind.PreSample);
    string inCounts = string.Join(",", rin.Messages.Where(m => $"{m["kind"]}" == "log").Select(m => $"{m["text"]}"));
    Check("in filter: a slot's chain, a node's chain, not what's built on it, the node itself, a variable not the node's input", inError is null && inCounts == "1,0,1,0,1,1", inError ?? inCounts);
    // In a branch, Swarm's nodes can be bypassed: it only changes copies, and all of it goes back.
    (WorkflowGenerator gn, string branchError) = Later("on pre_sample:\n    @model = branch id(20).MODEL:\n        bypass LoraLoader", null, HookKind.PreSample);
    Check("building: a branch leaves what Swarm reuses as it was", branchError is null && CacheUntouched(gn) && gn.Workflow.ContainsKey("20"), branchError);
}

// ---- Workflow diff ----
{
    ObjectInfo dinfo = MockInfo();
    Func<string, string, JToken, string> dparam = (id, input, v) => input is "seed" or "noise_seed" ? "seed" : null;
    JObject RunOn(JObject workflow, string source, params HookKind[] hooks)
    {
        WorkflowGenerator g = new() { Workflow = (JObject)workflow.DeepClone() };
        g.CurrentModel = new WGNodeData(["4", 0], g, WGNodeData.DT_MODEL, null);
        g.CurrentTextEnc = new WGNodeData(["4", 1], g, WGNodeData.DT_TEXTENC, null);
        g.CurrentVae = new WGNodeData(["4", 2], g, WGNodeData.DT_VAE, null);
        PatchRun run = new(g, Parser.ParseSource(source)) { Info = dinfo };
        run.Plan();
        foreach (HookKind h in hooks.Length > 0 ? hooks : [HookKind.Raw])
        {
            run.RunHook(h);
        }
        run.Validate();
        return g.Workflow;
    }
    void RoundTrip(string name, JObject original, JObject edited, Func<FlyPatch.Diff.WorkflowDiff, string, bool> extra = null)
    {
        FlyPatch.Diff.WorkflowDiff d = new() { Original = original, Edited = edited, Info = dinfo, ParamOf = dparam };
        d.Match();
        d.Generate();
        string script = FlyPatch.Diff.WorkflowDiff.Compose(d.Statements);
        if (verbose)
        {
            Console.WriteLine($"--- diff {name} ---\n{script}");
        }
        try
        {
            JObject result = script.Length == 0 ? original : RunOn(original, script);
            List<string> remaining = FlyPatch.Diff.WorkflowDiff.Remaining(result, edited, dinfo, dparam);
            Check($"diff {name}: round trip", remaining.Count == 0, string.Join("; ", remaining) + "\n" + script);
            if (extra is not null)
            {
                Check($"diff {name}: script", extra(d, script), script + string.Join("; ", d.Notes));
            }
        }
        catch (Exception ex)
        {
            Check($"diff {name}: round trip", false, ex.Message + "\n" + script);
        }
    }
    RoundTrip("values", BaseWorkflow(), RunOn(BaseWorkflow(), "set SwarmKSampler { cfg: 4.5, steps: 30 }"), (d, s) => s.Contains("set SwarmKSampler { steps: 30, cfg: 4.5 }"));
    RoundTrip("splice chain", BaseWorkflow(), RunOn(BaseWorkflow(), "splice VAEDecode:\n    new ImageSharpen { image: $in }\n    new ImageScaleBy { image: $prev, upscale_method: \"lanczos\", scale_by: 1.5 }"),
        (d, s) => s.StartsWith("splice VAEDecode:\n\tnew ImageSharpen { image: $in }\n") && s.Contains("new ImageScaleBy { image: $prev, upscale_method: \"lanczos\", scale_by: 1.5 }"));
    // Swarm writes some optional inputs as null; ComfyUI drops them, which isn't a change.
    JObject withNulls = BaseWorkflow();
    withNulls["10"]["inputs"]["model_negative"] = JValue.CreateNull();
    withNulls["6"]["inputs"]["lora_hooks"] = JValue.CreateNull();
    RoundTrip("null inputs are the same as missing", withNulls, BaseWorkflow(), (d, s) => s.Length == 0);
    RoundTrip("new node of an existing class", BaseWorkflow(), RunOn(BaseWorkflow(), "d2 = new VAEDecode { samples: SwarmKSampler, vae: CheckpointLoaderSimple.VAE }\nnew SwarmSaveImageWS { images: d2, bit_depth: \"16bit\" }\nid(9).bit_depth = \"16bit\""),
        (d, s) => s.Contains("SwarmSaveImageWS[first].bit_depth = \"16bit\"") && !s.Contains("not new"));
    // Selector positions count Swarm's nodes as of the hook's start: created nodes don't count, removed ones keep their place.
    JObject twoSaves = BaseWorkflow();
    twoSaves["100"] = JObject.Parse("""{"class_type": "ImageSharpen", "inputs": {"image": ["8", 0], "sharpen_radius": 1, "sigma": 1.0, "alpha": 1.0}}""");
    twoSaves["101"] = JObject.Parse("""{"class_type": "SwarmSaveImageWS", "inputs": {"images": ["100", 0], "bit_depth": "8bit"}}""");
    JObject removedBoth = RunOn(twoSaves, "remove SwarmSaveImageWS[0]\nremove SwarmSaveImageWS[1]");
    Check("index: removing [0] doesn't shift [1]", !removedBoth.Properties().Any(p => $"{p.Value["class_type"]}" == "SwarmSaveImageWS"));
    JObject withNewDecode = RunOn(BaseWorkflow(), "d2 = new VAEDecode { samples: SwarmKSampler, vae: CheckpointLoaderSimple.VAE }\nid(9).images = VAEDecode[last]\nx = new ImageSharpen { image: d2 }\ny = new ImageSharpen { image: d2, alpha: 0.5 }\nImageSharpen(new)[1].sigma = 2.0\nnew SwarmSaveImageWS { images: y, bit_depth: \"8bit\" }", HookKind.Raw);
    Check("index: created nodes aren't counted", $"{withNewDecode["9"]["inputs"]["images"][0]}" == "8", withNewDecode["9"].ToString(Formatting.None));
    Check("index: (new)[n] counts created nodes", withNewDecode.Properties().Count(p => $"{p.Value["class_type"]}" == "ImageSharpen" && p.Value["inputs"]["sigma"].Value<double>() == 2.0 && p.Value["inputs"]["alpha"].Value<double>() == 0.5) == 1);
    string removedPick = null;
    try
    {
        RunOn(twoSaves, "remove SwarmSaveImageWS[1]\nSwarmSaveImageWS[1].bit_depth = \"16bit\"");
    }
    catch (Exception ex)
    {
        removedPick = ex.Message;
    }
    Check("index: a removed position matches nothing", removedPick is not null && removedPick.Contains("matched no nodes"), removedPick);
    RoundTrip("splice on model", BaseWorkflow(), RunOn(BaseWorkflow(), "splice SwarmKSampler.model:\n    new FreeU_V2 { model: $in }"), (d, s) => s == "splice CheckpointLoaderSimple:\n\tnew FreeU_V2 { model: $in }\n");
    RoundTrip("splice with a side node", BaseWorkflow(), RunOn(BaseWorkflow(), "up = new UpscaleModelLoader { model_name: \"4x-UltraSharp.pth\" }\nbig = new ImageUpscaleWithModel { upscale_model: up, image: VAEDecode }\nid(9).images = big"),
        (d, s) => s.Contains("upscale_model_loader = new UpscaleModelLoader { model_name: \"4x-UltraSharp.pth\" }") && s.Contains("upscale_model: upscale_model_loader.UPSCALE_MODEL, image: $in"));
    RoundTrip("tiled reroute", BaseWorkflow(), RunOn(BaseWorkflow(), "for dec in VAEDecode:\n    tiled = new VAEDecodeTiled { samples: dec.samples, vae: dec.vae, tile_size: 768 }\n    reroute dec -> tiled"),
        (d, s) => s.Contains("tile_size: 768") && !s.Contains("overlap"));
    // Optional inputs left out stay unset, so they're written even when they equal a default.
    Check("diff: only required defaults are left out", FlyPatch.Diff.WorkflowDiff.IsFilledDefault(dinfo.Get("VAEDecodeTiled"), "overlap", 64) && !FlyPatch.Diff.WorkflowDiff.IsFilledDefault(dinfo.Get("VAEDecodeTiled"), "tile_size", 768)
        && !FlyPatch.Diff.WorkflowDiff.IsFilledDefault(dinfo.Get("SwarmKSampler"), "model_negative", JValue.CreateNull()) && !FlyPatch.Diff.WorkflowDiff.IsFilledDefault(null, "x", 1)
        && !FlyPatch.Diff.WorkflowDiff.IsFilledDefault(dinfo.Get("UpscaleModelLoader"), "model_name", "4x-UltraSharp.pth"));
    RoundTrip("seed is a Swarm param", BaseWorkflow(), RunOn(BaseWorkflow(), "SwarmKSampler.noise_seed = 5"), (d, s) => s.Length == 0 && d.ParamChanges.Count == 1 && $"{d.ParamChanges[0]["code"]}" == "SwarmKSampler.noise_seed = 5");
    JObject sharpened = RunOn(BaseWorkflow(), "splice VAEDecode:\n    new ImageSharpen { image: $in }");
    RoundTrip("bypass", sharpened, BaseWorkflow(), (d, s) => s.Contains("bypass ImageSharpen.image"));
    JObject extraSave = BaseWorkflow();
    extraSave["100"] = JObject.Parse("""{"class_type": "ImageSharpen", "inputs": {"image": ["8", 0], "sharpen_radius": 1, "sigma": 1.0, "alpha": 1.0}}""");
    extraSave["101"] = JObject.Parse("""{"class_type": "SwarmSaveImageWS", "inputs": {"images": ["100", 0], "bit_depth": "8bit"}}""");
    RoundTrip("remove", extraSave, BaseWorkflow(), (d, s) => s.IndexOf("remove SwarmSaveImageWS[last]") >= 0 && s.IndexOf("remove SwarmSaveImageWS[last]") < s.IndexOf("remove ImageSharpen"));
    // Different IDs (eg a workflow rebuilt by hand): matched by class and links.
    string renumbered = BaseWorkflow().ToString();
    foreach (string id in new[] { "10", "4", "5", "6", "7", "8", "9" })
    {
        renumbered = renumbered.Replace($"\"{id}\"", $"\"2{id}\"");
    }
    FlyPatch.Diff.WorkflowDiff byStructure = new() { Original = BaseWorkflow(), Edited = JObject.Parse(renumbered), Info = dinfo, ParamOf = dparam };
    byStructure.Match();
    byStructure.Generate();
    Check("diff: renumbered workflow matches by structure", byStructure.MatchedByStructure == 7 && byStructure.Statements.Count == 0, $"{byStructure.MatchedByStructure} / {string.Join("; ", byStructure.Statements)}");
    // Saved (UI) format: widget values by position, a seed control value, a reroute and a muted node.
    JObject ui = JObject.Parse("""
    {
      "nodes": [
        {"id": 4, "type": "CheckpointLoaderSimple", "mode": 0, "inputs": [], "outputs": [{"name": "MODEL", "type": "MODEL"}, {"name": "CLIP", "type": "CLIP"}, {"name": "VAE", "type": "VAE"}], "widgets_values": ["x.safetensors"]},
        {"id": 11, "type": "Reroute", "mode": 0, "inputs": [{"name": "", "type": "*", "link": 1}], "outputs": [{"name": "", "type": "MODEL"}]},
        {"id": 10, "type": "SwarmKSampler", "mode": 0, "inputs": [{"name": "model", "type": "MODEL", "link": 2}], "outputs": [{"name": "LATENT", "type": "LATENT"}], "widgets_values": [42, "randomize", 25, 6.5, -1]},
        {"id": 12, "type": "ImageSharpen", "mode": 2, "inputs": [], "outputs": [], "widgets_values": [1, 1.0, 1.0]},
        {"id": 13, "type": "Note", "mode": 0, "widgets_values": ["hello"]}
      ],
      "links": [[1, 4, 0, 11, 0, "MODEL"], [2, 11, 0, 10, 0, "MODEL"]]
    }
    """);
    List<string> uiNotes = [];
    JObject api = FlyPatch.Diff.WorkflowFormat.ToApi(ui, dinfo, uiNotes, out string uiFormat);
    Check("ui format: detected", uiFormat == "ui");
    Check("ui format: widgets by position, seed control skipped", api["10"]?["inputs"]?.ToString(Formatting.None) == """{"model":["4",0],"noise_seed":42,"steps":25,"cfg":6.5,"sigma_max":-1}""", api["10"]?.ToString(Formatting.None));
    Check("ui format: notes, reroutes and muted nodes left out", api.Count == 2 && uiNotes.Count == 1, string.Join(",", api.Properties().Select(p => p.Name)) + " / " + string.Join("; ", uiNotes));
    Check("api format: detected", FlyPatch.Diff.WorkflowFormat.ToApi(BaseWorkflow(), dinfo, [], out string apiFormat) is not null && apiFormat == "api");
    // The Diff writes multi-line text as a """triple-quoted""" string: it must read back as the same text.
    string multiLine = "two\nlines with \"quotes\"";
    string tripleLiteral = FlyPatch.Diff.WorkflowDiff.Literal(multiLine);
    string readText = null;
    try
    {
        (WorkflowGenerator gt, PatchRun rt) = Run($"x = new CLIPTextEncode {{ text: {tripleLiteral}, clip: id(4).1 }}");
        readText = $"{gt.Workflow[rt.Created.Single()]["inputs"]["text"]}";
    }
    catch (Exception ex)
    {
        readText = $"(error: {ex.Message})";
    }
    Check("diff: multi-line text literal round trip", readText == multiLine, $"{tripleLiteral} -> {readText}");
}

// ---- new ----
{
    string bare = Err("SwarmKSampler { cfg: 4 }");
    Check("new: braces without 'new' or 'set' explain both", bare is not null && bare.Contains("new SwarmKSampler {") && bare.Contains("set SwarmKSampler {"), bare);
    string noBraces = Err("x = new ImageSharpen");
    Check("new: needs the input braces", noBraces is not null && noBraces.Contains("expected '{'"), noBraces);
    string inFilter = Err("set VAEDecode(from new ImageSharpen { image: id(8) }) { vae: id(4).2 }");
    Check("new: not where a node can't be created", inFilter is not null && inFilter.Contains("a new node can't be created here"), inFilter);
    Check("new: 'new' still works as a name", In(Run("new = 4\nSwarmKSampler.cfg = new").Item1, "10", "cfg").Value<double>() == 4);
    (WorkflowGenerator g, _) = Run("x = new FreeU_V2 { model: id(4).0 }.MODEL\nid(10).model = x");
    Check("new: output member after the literal", g.Workflow.Properties().Any(p => $"{p.Value["class_type"]}" == "FreeU_V2"));
}

// ---- param ----
{
    (WorkflowGenerator g1, _) = Run("param strength = 0.3 between 0 and 1\nSwarmKSampler.cfg = strength * 10");
    Check("param: default value", In(g1, "10", "cfg").Value<double>() == 3, $"{In(g1, "10", "cfg")}");
    (WorkflowGenerator g2, _) = Run("param method = \"lanczos\" in [\"lanczos\", \"bilinear\"]  # how to scale\nsplice VAEDecode:\n    new ImageScaleBy { image: $in, upscale_method: method, scale_by: 1.5 }");
    Check("param: choice value", g2.Workflow.Properties().Any(p => $"{p.Value["inputs"]?["upscale_method"]}" == "lanczos"));
    string e8 = Err("on model:\n    param x = 1");
    Check("param: top level only", e8 is not null && e8.Contains("only works at the top level"), e8);
    string e9 = Err("param x = 1 between 2 and 3");
    Check("param: default must be in range", e9 is not null && e9.Contains("must be between"), e9);
    string e10 = Err("param x = \"a\" in [\"b\", \"c\"]");
    Check("param: default must be a choice", e10 is not null && e10.Contains("one of the choices"), e10);
    string fromNode = "param up = \"none\" in ImageScaleBy.upscale_method as \"Method\"  # how\nparam q = \"\" in \"CheckpointLoaderSimple\".\"ckpt_name\"\nparam u = \"\" in NoSuchNode.x\nparam n = \"\" in SwarmKSampler.cfg\nparam plain = \"a\" in [\"a\"]\n";
    ParamStmt nodeParam = (ParamStmt)Parser.ParseSource(fromNode).Statements[0];
    Check("param in Node.input: parsed, with its label", nodeParam.ChoicesClass == "ImageScaleBy" && nodeParam.ChoicesInput == "upscale_method" && nodeParam.Choices is null && nodeParam.Label == "Method");
    JObject paramChoices = FlyPatch.FlyPatchAPI.ParamChoices(null, fromNode, MockInfo());
    Check("param in Node.input: lists the input's choices, for known dropdowns only", string.Join(",", paramChoices.Properties().Select(p => p.Name)) == "up,q" && paramChoices["up"].Any(o => $"{o}" == "lanczos") && $"{paramChoices["q"][0]}" == "x.safetensors", $"{paramChoices}");
    Check("param in Node.input: none for a script that doesn't parse", FlyPatch.FlyPatchAPI.ParamChoices(null, "param x = \"\" in A.", MockInfo()).Count == 0);
    (WorkflowGenerator g3, _) = Run("param method = \"lanczos\" in ImageScaleBy.upscale_method\nsplice VAEDecode:\n    new ImageScaleBy { image: $in, upscale_method: method, scale_by: 1.5 }");
    Check("param in Node.input: default value", g3.Workflow.Properties().Any(p => $"{p.Value["inputs"]?["upscale_method"]}" == "lanczos"));
    PatchRun runOther = new(g3, Parser.ParseSource("param up = \"none\" in ImageScaleBy.upscale_method")) { Info = MockInfo(), IsPreview = true, Settings = new() { ["up"] = "brand new" } };
    Check("param in Node.input: values outside the list are fine", runOther.ParamValue((ParamStmt)runOther.Script.Statements[0]).StringValue == "brand new");
    string e11 = Err("param x = 1 in ImageScaleBy.upscale_method");
    Check("param in Node.input: needs a text default", e11 is not null && e11.Contains("text default"), e11);
    string e12 = Err("param x = \"\" in ImageScaleBy");
    Check("param in Node.input: needs an input", e12 is not null && e12.Contains("input name"), e12);
    string e13 = Err("param x = \"\" in 5");
    Check("param in: needs a list or a node input", e13 is not null && e13.Contains("expected a list of choices"), e13);
    Check("param: 'param' and 'use' still work as names", In(Run("param = 2\nuse = param + 1\nSwarmKSampler.cfg = use").Item1, "10", "cfg").Value<double>() == 3);
}

// ---- Hover spans: which nodes each selector or name stood for ----
{
    (WorkflowGenerator g, PatchRun run) = Run("dec = VAEDecode[last]\nSwarmKSampler.cfg = 3\nlog dec");
    string Span(string key) => run.Spans.TryGetValue(key, out (int EndCol, HashSet<string> Ids) span) ? $"{span.EndCol}:{string.Join(",", span.Ids.Order())}" : "none";
    Check("spans: selector with index", Span("1:7") == "22:8", Span("1:7"));
    Check("spans: bare class name", Span("2:1") == "14:10", Span("2:1"));
    Check("spans: variable", Span("3:5") == "8:8", Span("3:5"));
}

// ---- Time and size limits: a script can't run forever or use up the server's memory ----
{
    string Repeat(string text, int count) => string.Concat(Enumerable.Repeat(text, count));
    // A chain of nodes of one class after the base workflow's decode.
    JObject Sharpens(int nodes)
    {
        JObject workflow = BaseWorkflow();
        for (int i = 0; i < nodes; i++)
        {
            workflow[$"{1000 + i}"] = new JObject() { ["class_type"] = "ImageSharpen", ["inputs"] = new JObject() { ["image"] = new JArray(i == 0 ? "8" : $"{999 + i}", 0), ["sharpen_radius"] = 1, ["sigma"] = 1.0, ["alpha"] = 0.5 } };
        }
        return workflow;
    }
    // Runs a script with a short time limit (or a given one), and returns the error, if any.
    string Limited(string source, JObject workflow = null, double seconds = 0.3, SwarmUI.Text2Image.T2IParamInput input = null)
    {
        WorkflowGenerator g = new() { Workflow = workflow ?? BaseWorkflow(), LastID = 5000, UserInput = input };
        StageState.For(g).ScriptTimeLimit = TimeSpan.FromSeconds(seconds);
        try
        {
            PatchRun run = new(g, Parser.ParseSource(source)) { Info = MockInfo() };
            run.Plan();
            run.RunHook(HookKind.Raw);
            run.Validate();
            return null;
        }
        catch (Exception ex)
        {
            return ex is TaskCanceledException ? "canceled" : ex.Message;
        }
    }
    void TooMuch(string name, string error, string expected) => Check($"limits: {name}", error is not null && error.Contains(expected), error);
    System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
    TooMuch("loops inside each other stop after the time limit", Limited("on raw:\n\tx = 0\n\tfor a in ImageSharpen:\n\t\tfor b in ImageSharpen:\n\t\t\tfor c in ImageSharpen:\n\t\t\t\tx = x + 1", Sharpens(300)), "took longer than 0.3 seconds");
    TooMuch("filters inside each other stop after the time limit", Limited("x = " + Repeat("ImageSharpen(from ", 20) + "ImageSharpen" + Repeat(")", 20), Sharpens(20)), "took longer than 0.3 seconds");
    TooMuch("branches in loops stop after the time limit", Limited("on raw:\n\tfor a in ImageSharpen:\n\t\tfor b in ImageSharpen:\n\t\t\tx = branch VAEDecode[last]:\n\t\t\t\ty = 1", Sharpens(300)), "took longer than 0.3 seconds");
    Check("limits: the time limit stops them in time", watch.Elapsed.TotalSeconds < 5, $"{watch.Elapsed}");
    // The time is shared by a generation's scripts, and only counts while they run.
    WorkflowGenerator shared = new() { Workflow = Sharpens(300) };
    StageState.For(shared).ScriptTimeLimit = TimeSpan.FromSeconds(0.3);
    PatchRun first = new(shared, Parser.ParseSource("on raw:\n\tx = 1")) { Info = MockInfo() };
    first.Plan();
    Thread.Sleep(400);
    first.RunHook(HookKind.Raw);
    Check("limits: time between the scripts' parts doesn't count", StageState.For(shared).ScriptTime.Elapsed.TotalSeconds < 0.3 && !StageState.For(shared).ScriptTime.IsRunning);
    StageState.For(shared).ScriptTimeLimit = TimeSpan.Zero;
    string second = null;
    try
    {
        new PatchRun(shared, Parser.ParseSource("x = 1")) { Info = MockInfo() }.Plan();
    }
    catch (Exception ex)
    {
        second = ex.Message;
    }
    TooMuch("a later script doesn't get new time", second, "took longer than 0 seconds");
    using CancellationTokenSource interrupt = new();
    interrupt.Cancel();
    Check("limits: an interrupted generation stops quietly", Limited("x = 1", input: new(null) { InterruptToken = interrupt.Token }) == "canceled");
    Check("limits: an interrupt doesn't matter to previews", OnPreview(interrupt.Token) is null);
    string OnPreview(CancellationToken token)
    {
        try
        {
            new PatchRun(new WorkflowGenerator() { Workflow = BaseWorkflow(), UserInput = new(null) { InterruptToken = token } }, Parser.ParseSource("x = 1")) { Info = MockInfo(), IsPreview = true }.Plan();
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }
    TooMuch("doubling a text", Limited("x = \"aaaaaaaaaa\"\n" + Repeat("x = x + x\n", 40), seconds: 10), "this big can't be built");
    TooMuch("doubling a list", Limited("x = [1]\n" + Repeat("x = x + x\n", 40), seconds: 10), "this big can't be built");
    TooMuch("lists holding a list twice", Limited("x = [1]\n" + Repeat("x = [x, x]\n", 40) + "y = str(x)", seconds: 10), "this big can't be built");
    TooMuch("objects holding a list twice", Limited("x = [1]\n" + Repeat("x = { a: x, b: x }\n", 40), seconds: 10), "this big can't be built");
    string big = "x = \"aaaaaaaaaa\"\n" + Repeat("x = x + x\n", 19);
    TooMuch("many big texts", Limited(big + string.Concat(Enumerable.Range(0, 40).Select(i => $"y{i} = x + \"{i}\"\n")), seconds: 10), "too much text or data");
    TooMuch("a big text in many nodes", Limited(big + "for a in ImageSharpen:\n\ta.sharpen_radius = x", Sharpens(100), 10), "too much text or data");
    TooMuch("a big text converted many times", Limited(big + "on raw:\n\tfor a in ImageSharpen:\n\t\ty = lower(x)", Sharpens(100), 10), "too much text or data");
    TooMuch("creating nodes in loops", Limited("on raw:\n\tfor a in ImageSharpen:\n\t\tfor b in ImageSharpen:\n\t\t\tn = new ImageSharpen { image: a }", Sharpens(60), 10), "creates too many nodes");
    TooMuch("copying chains in loops", Limited("on raw:\n\tfor a in ImageSharpen:\n\t\tx = branch ImageSharpen[last]:\n\t\t\tImageSharpen[first].sigma = 2.0", Sharpens(60), 10), "creates too many nodes");
    // An embedded image is bigger than what a script may build, and can still be read, compared and passed on.
    JObject embedded = Sharpens(1);
    embedded["2000"] = new JObject() { ["class_type"] = "SwarmLoadImageB64", ["inputs"] = new JObject() { ["image_base64"] = Repeat("abcdefghij", 2_000_000) } };
    string passedOn = Limited("on raw:\n\tx = id(2000).image_base64\n\tif x == \"no\":\n\t\tfail \"wrong\"\n\tid(2000).image_base64 = x\n\tfor a in id(2000)(image_base64 ~ \"abc\"):\n\t\ta.image_base64 = a.image_base64", embedded, 10);
    Check("limits: big existing values can be read and passed on", passedOn is null, passedOn);
    string tooLong = "# " + Repeat("a", Lexer.MaxLength) + "\nx = new Missing { }";
    string lengthError = null;
    int cached = ScriptCache.Cache.Count;
    try
    {
        ScriptCache.Get(tooLong);
    }
    catch (Exception ex)
    {
        lengthError = ex.Message;
    }
    TooMuch("a script too long", lengthError, "too long");
    Check("limits: a script too long isn't cached or searched", ScriptCache.Cache.Count == cached && NodeSources.Find(tooLong).Count == 0 && ModelSources.Find(tooLong).Count == 0 && FlyPatch.FlyPatchAPI.ParamChoices(null, tooLong, MockInfo()).Count == 0);
    // Scripts that do a lot, but nothing pathological, are far from the time limit.
    string heavy = Limited(Repeat("for a in ImageSharpen:\n\ta.sigma = a.sigma + 0.1\n\ty = ImageSharpen[last].image\n", 5) + "for a in ImageSharpen:\n\tfor b in ImageSharpen(from a)?:\n\t\tb.alpha = 0.2", Sharpens(150), 10);
    Check("limits: a heavy but ordinary script works", heavy is null, heavy);
}

// ---- Depth limits: nothing in a script or workflow may overflow the stack (which would end the whole process, these tests included) ----
{
    // Runs on a thread with a stack of the given size (a server thread has 1536 KB, but other code's frames are on it too). Returns the error, if any.
    string OnStack(int kilobytes, Action action)
    {
        string error = null;
        Thread thread = new(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
        }, kilobytes * 1024);
        thread.Start();
        thread.Join();
        return error;
    }
    string Repeat(string text, int count) => string.Concat(Enumerable.Repeat(text, count));
    string TooDeep(string source) => OnStack(1024, () => Run(source));
    foreach ((string name, string source) in new[]
    {
        ("sum", "x = 1" + Repeat(" + 1", 5000)), ("and", "x = 1" + Repeat(" and 1", 5000)), ("text", "x = \"a\"" + Repeat(" + \"a\"", 5000)),
        ("members", "x = VAEDecode[last]" + Repeat(".samples", 5000)), ("in a block", "on raw:\n    x = 1" + Repeat(" + 1", 5000)),
        ("sums in sums", "x = " + Repeat("(", 90) + "1" + Repeat(Repeat(" + 1", 90) + ")", 90))
    })
    {
        string deep = TooDeep(source);
        Check($"depth: an endless expression is an error ({name})", deep is not null && deep.Contains("too long or too deeply nested"), deep);
    }
    string nestedList = TooDeep("on raw:\n    x = [1]\n" + Repeat("    ", 1) + "for a in CLIPTextEncode:\n        for b in CLIPTextEncode:\n            for c in CLIPTextEncode:\n                for d in CLIPTextEncode:\n                    for e in CLIPTextEncode:\n                        for f in CLIPTextEncode:\n                            x = [x]\n    log x");
    Check("depth: a list nested by loops is an error", nestedList is not null && nestedList.Contains("nested more than 50"), nestedList);
    string nestedObject = TooDeep("x = " + Repeat("{ a: ", 60) + "1" + Repeat(" }", 60));
    Check("depth: an object nested too deep is an error", nestedObject is not null && nestedObject.Contains("nested more than 50"), nestedObject);
    Check("depth: ordinary long expressions and nested values work", TooDeep("x = 1" + Repeat(" + 1", 150) + "\nif x != 151:\n    fail \"wrong\"\ny = " + Repeat("[", 40) + "x" + Repeat("]", 40) + "\nlog y\nz = [x] + [y] + [x]\nlog z") is null);
    Check("depth: the limit resets after an error (has_model)", TooDeep("a = has_model(\"x\", folder: \"../bad\")\nx = 1" + Repeat(" + 1", 150)) is null);
    // The worst nested blocks the parser allows, with a long expression inside.
    string branches = "on raw:\n";
    for (int i = 0; i < 90; i++)
    {
        branches += Repeat("\t", i + 1) + "x = branch VAEDecode[last]:\n";
    }
    string branchError = OnStack(1280, () => Run(branches + Repeat("\t", 91) + "y = 1" + Repeat(" + 1", 5000)));
    Check("depth: nested branches with an endless expression is an error", branchError is not null && branchError.Contains("too long or too deeply nested"), branchError);
    // A long chain of nodes, changed at its start, in a branch.
    JObject LongChain(int nodes)
    {
        JObject workflow = BaseWorkflow();
        for (int i = 0; i < nodes; i++)
        {
            workflow[$"{1000 + i}"] = new JObject() { ["class_type"] = "ImageSharpen", ["inputs"] = new JObject() { ["image"] = new JArray(i == 0 ? "8" : $"{999 + i}", 0), ["sharpen_radius"] = 1, ["sigma"] = 1.0, ["alpha"] = 0.5 } };
        }
        return workflow;
    }
    WorkflowGenerator longChain = new() { Workflow = LongChain(2000), LastID = 5000 };
    string chainError = OnStack(256, () =>
    {
        PatchRun run = new(longChain, Parser.ParseSource("on raw:\n    x = branch id(2999):\n        id(1000).sigma = 2.0\n    id(9).images = x")) { Info = MockInfo() };
        run.Plan();
        run.RunHook(HookKind.Raw);
        run.Validate();
    });
    Check("depth: a branch of a long chain works", chainError is null && $"{longChain.Workflow["1000"]["inputs"]["sigma"]}" == "1" && Link(longChain.Workflow["9"]["inputs"]["images"]).StartsWith("6")
        && longChain.Workflow.Properties().Count(p => $"{p.Value["class_type"]}" == "ImageSharpen") == 4000, $"{chainError} {longChain.Workflow.Count}");
    // A long chain of new nodes whose IDs run against their links, so the first node to write needs all others first.
    JObject backwards = BaseWorkflow();
    for (int i = 0; i < 2000; i++)
    {
        backwards[$"{1000 + i}"] = new JObject() { ["class_type"] = "ImageSharpen", ["inputs"] = new JObject() { ["image"] = i == 1999 ? new JArray("8", 0) : new JArray($"{1001 + i}", 0), ["sharpen_radius"] = 1, ["sigma"] = 1.0, ["alpha"] = 0.5 } };
    }
    FlyPatch.Diff.WorkflowDiff chainDiff = new() { Original = BaseWorkflow(), Edited = backwards, Info = MockInfo() };
    string diffError = OnStack(256, () =>
    {
        chainDiff.Match();
        chainDiff.Generate();
    });
    Check("depth: a diff with a long chain of new nodes works", diffError is null && chainDiff.Statements.Count == 2000 && chainDiff.Statements[0].Contains("VAEDecode") && chainDiff.Statements[1].StartsWith("image_sharpen2 = "), $"{diffError} {chainDiff.Statements.Count} {chainDiff.Statements.FirstOrDefault()}");
}

Console.WriteLine($"\n{pass} passed, {fail} failed");
return fail == 0 ? 0 : 1;
