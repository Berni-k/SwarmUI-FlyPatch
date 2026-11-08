# FlyPatch Language Specification

**Status:** Draft v0.1. Nothing is implemented yet, and anything here may change.

FlyPatch is a SwarmUI extension. It lets the user write a short, human-readable script (a *patch*) in a generation parameter. The patch then modifies the ComfyUI workflow that Swarm generates for that generation, on the fly.

Typical uses:

- Setting node inputs that Swarm has no parameter for (sampler `sigma_max`, `rho`, tiled-sampling tile sizes, model sampling shift, ...).
- Adding model patches (FreeU, PAG, SAG, model-only LoRAs, custom-node model patches).
- Changing conditioning (zeroing negatives, timestep ranges, extra conditioning).
- Processing the latent between steps (latent upscales, noise injection, extra sampling passes).
- Post-processing chains on the image (model upscales, sharpening, color correction, custom-node detailers).
- Saving intermediate results as extra outputs, for debugging or comparison.
- Removing or bypassing nodes that Swarm adds.

---

## 1. Design goals

1. **Human-writable.** Line-based, indentation for blocks, no mandatory punctuation soup. Someone who has looked at a Comfy graph should be able to read a patch without the spec.
2. **Robust against Swarm's dynamic IDs.** Swarm assigns most node IDs on the fly (from 100 upward), and they shift depending on which features are on. Patches never *need* a node ID. They address nodes through **hooks** (Swarm's own tracked data, such as "the current model"), **selectors** (class, inputs, graph relations), and **names** (local to the patch).
3. **Fail loudly and precisely.** A wrong patch should fail the generation with a message that has a line number, rather than silently producing a different image. Model lookups that match more than one model are errors, not guesses.
4. **Works with custom nodes.** Any node class known to the Comfy backend can be used. Input names, output names, types and model lists come from Comfy's `object_info`, so nothing is hardcoded.
5. **Small.** No user-defined functions, no general loops beyond iterating selector matches. If a patch needs real programming, it should become a real extension.

---

## 2. Quick taste

```
# Tweak a value Swarm doesn't expose
set SwarmKSampler { sigma_max: 14.6, rho: 7 }

# Patch the base model before sampling
on model:
    @model = FreeU_V2 { model: @model, b1: 1.3, b2: 1.4, s1: 0.9, s2: 0.2 }

# Upscale the final image with an upscale model, found by fuzzy name
on image:
    up = UpscaleModelLoader { model_name: model("UltraSharp") }
    big = ImageUpscaleWithModel { upscale_model: up, image: @image }
    @image = ImageScaleBy { image: big, upscale_method: "lanczos", scale_by: 0.5 }
```

---

## 3. Lexical structure

- **Encoding:** UTF-8 text from the parameter's textarea.
- **Comments:** `#` to end of line, except inside strings.
- **Lines and blocks:** one statement per line. A line ending in `:` opens a block. The block is every following line indented further than the opening line. Indent with spaces or tabs, but don't mix them within one block (that is an error). Blank and comment-only lines are ignored for indentation.
- **Line continuation:** a statement continues across lines while a `{`, `[` or `(` is still open, so node literals can be written vertically.
- **Identifiers:** `[A-Za-z_][A-Za-z0-9_]*`.
- **Quoted identifiers:** class names and input names that aren't valid identifiers (very common in custom node packs) can be written as strings: `"Image Blend (WAS)" { ... }`, `set "CR Upscale Image"."rescale_factor" = 2`.
- **Keywords:** `on`, `set`, `unset`, `reroute`, `splice`, `after`, `before`, `remove`, `bypass`, `save`, `if`, `elif`, `else`, `for`, `in`, `require`, `log`, `dump`, `fail`, `and`, `or`, `not`, `true`, `false`, `null`. Keywords are case-sensitive. A class with a keyword's name must be quoted.

### 3.1 Literals

| Kind | Examples | Notes |
|---|---|---|
| Integer | `20`, `-3`, `0xFF` | 64-bit; seeds may need the full range. |
| Float | `1.5`, `.5`, `1e-3`, `-0.25` | |
| String | `"text"`, `'text'` | Escapes: `\n \t \" \' \\`. |
| Long string | `"""multi\nline"""` | Raw, no escapes; handy for prompts. A leading newline is stripped. |
| Boolean | `true`, `false` | |
| Null | `null` | Means "unset" when assigned to an input. |
| List | `[1, 2, 3]` | Passed through as a JSON array. **Caution:** in Comfy's API format, a two-element `["id", n]` list *is* a link, so FlyPatch warns about a literal list that looks like one. |

---

## 4. Core concepts

### 4.1 The workflow

FlyPatch works on Swarm's generated workflow in ComfyUI **API format**: a map of `node id → { class_type, inputs }`. An input value is either a literal (a "widget value") or a **link** `[source_node_id, output_index]`.

### 4.2 Values

A value can be any of:

- a **literal** (§3.1),
- an **output reference**, meaning a link to a node output (§4.4),
- a **slot** (§6), which is Swarm's tracked data and is also an output reference,
- a **built-in variable** (`$steps`, `$model.class`, ...; §8),
- a **patch variable** (§5.1),
- an **expression** (§9),
- a **function call** such as `model("...")` (§10).

### 4.3 Node literals

```
ClassName { input: value, input2: value2 }
```

- Fields are separated by `,` or newlines. A trailing comma is allowed.
- Inputs that aren't given take their default from `object_info`, if one exists. A **required** input with no value and no default is an error.
- The class must exist in the backend's `object_info`. If it doesn't: `line 4: node class 'ImageSharpenX' is not installed on the ComfyUI backend (is a custom node pack missing?)`.
- Unknown input names are errors, with suggestions: `did you mean 'sharpen_radius'?`.
- A node literal used as a value creates the node and evaluates to its **first output**. Use `.name` to pick another output: `CheckpointLoaderSimple { ... }.VAE`.

### 4.4 Output and input references

- A **node** is either a patch-local name or a single-node selector. Writing the node on its own means its *first output*.
- **`node.X` in a value position** means:
  1. If `X` is an integer: the output at that index (`loader.2`).
  2. Else if `X` is one of the node's **output names** (from `object_info.output_name`): that output (`loader.VAE`).
  3. Else if `X` is one of the node's **output types**: the first output of that type (`loader.CLIP`).
  4. Else if `X` is one of the node's **inputs**: the input's *current value*. That is a literal, or the link it holds, so `SwarmKSampler.model` evaluates to "whatever feeds the sampler's model input".
  5. If `X` matches both an output and an input: error. Disambiguate with `node.out.X` or `node.in.X`.
- **`node.X` in a target position** (after `set`/`unset`, after `splice before`) always means **input `X`**.

### 4.5 Patch-created nodes

Nodes created by the patch are tracked. Some operations treat them specially. For example, `reroute` never rewires the patch's own new nodes into a loop (§7.3).

---

## 5. Names and assignment

### 5.1 `name = ...`

```
up    = UpscaleModelLoader { model_name: model("4x-UltraSharp") }   # creates a node
dec   = VAEDecode[last]                                                 # binds an existing node
scale = $width / 1024                                                   # plain value
```

- The right-hand side decides what the name holds: a **node** (from a node literal or a single-node selector), an **output reference** (`loader.VAE`, a slot), or a **plain value**.
- Names are scoped to the hook block they're defined in, plus nested blocks. Top-level names are visible everywhere *after* their definition, but a name bound to a node in one hook block can't be used in another block that runs **earlier** in the generation (§6.3).
- Reassigning a name is allowed and simply rebinds it. Nodes the name used to refer to stay in the workflow.
- A name can't shadow a slot (`@...`) or a built-in (`$...`), since those have sigils.

### 5.2 Slot assignment

`@slot = value` replaces Swarm's tracked data for that slot. See §6.

---

## 6. Hooks (`on` blocks)

Hooks are what makes FlyPatch robust. Swarm builds its workflow in ordered **steps**: load the model, encode prompts, sample, refine, decode, save, clean up. Each hook runs at a fixed point in that sequence, and gives access to **slots**, which are Swarm's own "current X" trackers at that point.

**Writing to a slot changes what every later Swarm step builds on.** Replace `@model` in `on model`, and the sampler, refiner, and anything else downstream automatically uses your patched model. No rewiring needed.

### 6.1 Hook table

| Hook | When it runs | Readable slots | Writable slots |
|---|---|---|---|
| `on model` | After the **base** model, its LoRAs and Swarm's own model patches are loaded; before prompts are encoded. | `@model @clip @vae` | `@model @clip @vae` |
| `on every_model` | Inside **every** model load: base, refiner, video model, segment re-loads, and so on. `$load.type` tells you which. | `@model @clip @vae` | `@model @clip @vae` |
| `on pre_sample` | After prompts, ControlNets and masks are set up; right before the main sampler. | `@model @clip @vae @positive @negative @latent @init_image @mask` | `@model @positive @negative @latent` |
| `on post_sample` | Right after the main sampler; before the refiner/upscale stage. | `@latent @model @vae @positive @negative` | `@latent` |
| `on pre_decode` | After the refiner stage; before the main VAE decode. | `@latent @vae` | `@latent @vae` |
| `on image` | Right after the main decode; before segment/detailer processing. | `@image @vae @init_image @mask` | `@image` |
| `on final_image` | After all of Swarm's image processing; right before the final save. Also covers video output. | `@media @image @vae` | `@media @image` |
| `on final` | After the save node exists; before Swarm's own post-cleanup. Graph-only: no slots. | (none) | (none) |
| `on raw` | After **everything**, including Swarm's cleanup. The last word on the final JSON. | (none) | (none) |
| `on priority(N)` | Escape hatch: run as a workflow step at numeric priority `N`. Slots behave as for the nearest named hook. | as nearest | as nearest |

**Statements outside any `on` block** run as if they were in `on final`. Simple `set` tweaks therefore work without boilerplate.

### 6.2 Slot semantics

- `@image`, `@latent` and `@media` all view Swarm's single "current media" tracker.
  - Reading `@image` when the current media is a latent **decodes it automatically** with the current VAE. Reading `@latent` from an image encodes it. Each conversion adds the node(s) once and reuses them.
  - Writing `@image` or `@latent` sets the current media and its data type.
  - `@media` is untouched, whatever type it is (useful for video).
- `@init_image` and `@mask` are read-only. They are the user's init image and mask, or `null` if there are none.
- Reading a slot that is unset at that point (for example, `@mask` with no mask) gives `null`.
- Assigning a value of the wrong Comfy type to a slot is an error: `@model` must be a `MODEL` output, and so on.

### 6.3 Multiple hooks and ordering

- A patch can have any number of `on` blocks, including the same hook more than once. They run in hook order. Equal hooks run in source order.
- A name defined in an earlier-running hook can be used in a later-running one (it refers to the same node). Using a name before the hook that defines it has run is an error.
- `on every_model` blocks run once per model load. Names defined inside them are local to that run.

---

## 7. Statements

### 7.1 `set`

```
set SwarmKSampler.sigma_max = 14.6
set SwarmKSampler { sigma_max: 14.6, rho: 7 }         # several inputs at once
set dec.vae = loader.VAE                              # input to a link
set VAEDecodeTiled? { tile_size: 768 }                # optional: no error if no match
```

- The target is a **selector** or a **name**. With a multi-match selector, the change applies to **every** match.
- A selector that matches nothing is an error, unless it is optional (`?`, §11.5).
- Setting a value to `null` removes the input, so the default applies on the Comfy side. (`unset X.y` does the same.)
- Unknown input names are errors (§4.3).

### 7.2 `unset`

```
unset SwarmKSampler.model_negative
```

Removes an input. Useful for dropping optional links that Swarm adds.

### 7.3 `reroute`

```
reroute old -> new
```

Every input anywhere in the graph that links to output `old` is changed to link to output `new`, **except**:

- inputs on nodes **upstream of `new`** (ancestors of `new`), which would otherwise create a cycle. This exception is what lets you build `new` from `old` and then reroute.
- inputs on `new` itself.

`old` and `new` are output references. If `old` has no consumers, the result is a warning, not an error.

### 7.4 `splice`

`splice` is shorthand for inserting a linear chain.

```
# After an output: all consumers of that output get the chain's result
splice after VAEDecode[last]:
    ImageSharpen { image: $in, sharpen_radius: 1, sigma: 0.5, alpha: 0.3 }
    ImageScaleBy { image: $prev, upscale_method: "lanczos", scale_by: 1.5 }

# Before one input: only that one input gets the chain's result
splice before SwarmKSampler[first].model:
    PerturbedAttentionGuidance { model: $in, scale: 3 }
```

- Each line of the block is a node literal, optionally named (`sharp = ImageSharpen { ... }`).
- `$in` is the original value: the output for `after`, or the input's current value for `before`.
- `$prev` is the previous line's node. On the first line it equals `$in`.
- The block's **last** node is the result. For `after`, FlyPatch does `reroute $in -> result`. For `before`, it sets that input to the result.
- With a multi-match selector, the splice is applied **once per match**, each with its own copy of the chain.

### 7.5 `remove` and `bypass`

```
remove PreviewImage?                 # delete nodes; error if anything still links to them
bypass ImageSharpen                  # delete, connecting consumers to the node's matching input
bypass SomeNode via image            # pick which input passes through
```

- `remove` fails if any remaining node still links to a removed node: `line 3: can't remove 'VAEDecode' (#8): still used by SwarmSaveImageWS (#9).images`.
- `bypass` reroutes each output `k` of the node to the first input whose Comfy type matches output `k`'s type, or to the `via` input. If no input matches, it is an error.

### 7.6 `save`

```
save @image                          # extra output image
save big as "upscaled"               # with a label
```

Adds an extra output using Swarm's own save mechanism, so the image shows up in the UI and history like any other output. Latents are decoded automatically. The label goes into the image metadata and the log. Video and audio outputs save with the matching Swarm save node.

### 7.7 `if` / `elif` / `else`

```
if $model.class ~ "flux":
    set SwarmKSampler.cfg = 1
elif $model.class == "stable-diffusion-xl-v1-base":
    on model:
        @model = FreeU_V2 { model: @model, b1: 1.3, b2: 1.4, s1: 0.9, s2: 0.2 }
else:
    log "FlyPatch: no tweaks for " + $model.class
```

- Conditions are expressions (§9). Values are truthy unless they are `false`, `null`, `0`, `""` or an empty selector result.
- `if` can wrap `on` blocks and vice versa. An `if` *inside* a hook is evaluated when that hook runs, so it can test `exists(...)` against the graph as it is at that moment.

### 7.8 `for`

```
for dec in VAEDecode:
    splice after dec:
        ImageSharpen { image: $in, sharpen_radius: 1, sigma: 0.5, alpha: 0.2 }
```

Iterates over the nodes a selector matches, in node order (§11.3). The match list is taken **once**, before the first iteration, so nodes created inside the loop are not visited.

### 7.9 `require`

```
require node "Image Blend (WAS)", "ColorMatch"
require model("4x-UltraSharp", folder: "upscale_models")
```

Fails early with a clear message if something is missing. Nothing else in the patch runs if a top-level `require` fails. A `require` inside a hook is checked when that hook runs.

### 7.10 Diagnostics: `log`, `dump`, `fail`

```
log "steps are " + $steps         # to the Swarm server log (info level)
dump                              # logs the full workflow JSON at this point
dump SwarmKSampler                # logs only the matching nodes
fail "This patch needs a refiner model set"
```

`fail` aborts the generation with that message, shown to the user as a normal Swarm error.

---

## 8. Built-in variables (`$...`)

| Variable | Meaning |
|---|---|
| `$seed`, `$steps`, `$cfg`, `$width`, `$height` | The user's main parameter values (after Swarm's defaults and aspect handling). |
| `$prompt`, `$negative` | Raw prompt text. |
| `$batch_index` | Index of this image within the batch. |
| `$model.name` | Main model name (`folder/file.safetensors`). |
| `$model.class` | Swarm model class ID (`stable-diffusion-xl-v1-base`, `flux-1-dev`, ...). |
| `$model.compat` | Swarm compat class ID (`stable-diffusion-xl-v1`, `flux-1`, ...). Better for "any Flux model" checks. |
| `$load.type` | In `on every_model`: `"Base"`, `"Refiner"`, `"Video"`, ... |
| `$param.<id>` | Any Swarm parameter by its ID (`$param.refinerupscale`, `$param.loras`). `null` if not set. |
| `$features` | List of feature flags the target backend supports. |

Built-ins are read-only.

---

## 9. Expressions

- **Arithmetic:** `+ - * / // %`. `//` is integer division. Integers stay integers unless a float or `/` is involved. When a float is written to an `INT` input, it is rounded, with a warning.
- **String concatenation:** `+` with at least one string. The other side is converted to a string.
- **Comparison:** `== != < <= > >=`.
- **Contains / matches:** `a ~ b` is a case-insensitive substring test. `a ~= "regex"` is a .NET regex match.
- **Logic:** `and`, `or`, `not`.
- **Grouping:** `( ... )`.
- **Built-in functions:** `min`, `max`, `round`, `floor`, `ceil`, `abs`, `int`, `float`, `str`, `lower`, `upper`, `exists(selector)`, `count(selector)`, `model(...)`, `has_model(...)`, `has_node("Class")`.

Precedence, highest first: unary `- not`, then `* / // %`, then `+ -`, then comparisons and `~ ~=`, then `and`, then `or`.

---

## 10. Model lookup

Comfy model inputs (`ckpt_name`, `lora_name`, `model_name`, `vae_name`, `control_net_name`, custom-node equivalents, ...) are **dropdowns** (`COMBO` inputs). They only accept one of a list of relative paths that ComfyUI scanned from its model folders, for example `upscale\4x-UltraSharp.pth` (note the OS-dependent separator). Swarm's ComfyUI is configured to also scan Swarm's model folders, so those lists include Swarm's models.

FlyPatch's `model(...)` turns a loose name into the exact entry Comfy expects.

### 10.1 Forms

```
model("4x-UltraSharp")                          # context-resolved
model("*UltraSharp*")                           # glob
model("upscale/4x-UltraSharp.pth")              # exact (either separator)
model("detail", folder: "loras")                # explicit Comfy folder, needed outside an input context
model("detail", any: true)                      # ambiguous match → pick the best rather than fail
has_model("4x-UltraSharp", folder: "upscale_models")   # boolean, never fails
```

### 10.2 Candidate list

1. **Input context:** when `model(...)` is the value of a node-literal field or a `set` target input, the candidates are that input's `COMBO` options from `object_info`. This works automatically for **any custom node** with a model dropdown.
2. **`folder:` given, or no input context:** list that Comfy folder (`checkpoints`, `loras`, `vae`, `upscale_models`, `controlnet`, `clip`, `clip_vision`, `unet`/`diffusion_models`, ...). FlyPatch uses Swarm's model registries where they exist (Stable-Diffusion, LoRA, VAE, ControlNet, Embedding, Clip, ...) and otherwise scans that subfolder of every configured model root.
3. If the input-context list is empty or the input is not a `COMBO` (some custom nodes take a free-text path), FlyPatch falls back to rule 2 when `folder:` is given. Otherwise it is an error.

### 10.3 Matching tiers

The query is normalised (separators unified, case-folded for comparison). Tiers are tried in order, and the **first tier with any match wins**:

1. Exact relative path.
2. Exact relative path, ignoring extension.
3. Exact file name (with or without extension), in any subfolder.
4. Glob match (`*`, `?`) against the relative path, if the query contains glob characters.
5. Case-insensitive substring of the file name.
6. Case-insensitive substring of the relative path.

If the winning tier has **one** match, that is the result. If it has **several**:

- by default, it is an error that lists up to 10 candidates: `line 7: model("UltraSharp") is ambiguous in upscale_models: '4x-UltraSharp.pth', 'old/4x-UltraSharp.pth' — be more specific, or pass any: true`.
- with `any: true`, FlyPatch picks the shortest relative path, then alphabetical order, and logs which one it chose.

**No match** is an error that lists the closest names by edit distance. The result is always written with the separator the target backend expects.

### 10.4 Caching

Candidate lists come from the cached `object_info`, which Swarm refreshes regularly. If a lookup fails against the cache, FlyPatch rescans that model folder on disk once before giving up, so a model added since the last refresh still resolves.

---

## 11. Selectors

A selector finds **existing** nodes in the workflow.

### 11.1 Class patterns

```
VAEDecode                    # exact class_type
"Image Blend (WAS)"          # quoted class name
VAEDecode|VAEDecodeTiled     # alternatives
*Sampler*                    # glob on class_type
#9                           # exact node ID (escape hatch; Swarm's fixed IDs are < 100)
```

### 11.2 Filters `( ... )`

Filters narrow the match. Several filters are combined with `and`. `or` and `not` work too.

```
CLIPTextEncode(text ~ "cat")              # input-value test
SwarmKSampler(steps > 10 and cfg < 3)
VAEDecode(from SwarmKSampler[last])       # takes any input from that node
LoraLoader(to SwarmKSampler)              # some output of it feeds that node
SwarmKSampler(has model_negative)         # input is present
SwarmKSampler(new)                        # created by this patch
SwarmKSampler(not new)                    # created by Swarm
```

Inside a filter, a bare input name is that input's current value. If the input holds a link, comparisons against literals are false.

### 11.3 Index

```
SwarmKSampler[first]   SwarmKSampler[last]   SwarmKSampler[0]   SwarmKSampler[-1]
```

Node order is **creation order**: Swarm's fixed IDs (< 100) first, in numeric order, then dynamic IDs in numeric order, then patch-created nodes. This matches the order in which Swarm built the graph, so `[first]` is normally the base sampler and `[last]` the final one.

### 11.4 Cardinality rules

- **Bulk contexts** accept any number of matches: `set`, `unset`, `remove`, `bypass`, `for`, `splice` (applied per match), `count`, `exists`.
- **Single contexts** need exactly one match: `name = Selector`, output references, `reroute`, slot assignment, node-literal fields. More than one match is an error that suggests `[first]`/`[last]`.

### 11.5 Optional `?`

Appending `?` to a selector (`VAEDecodeTiled?`, `SwarmKSampler[1]?`) turns "no match" from an error into a no-op for bulk contexts, or into `null` for single contexts.

---

## 12. Error handling

- **Parse errors** are reported before generation starts: `FlyPatch line 12, col 9: expected ':' after 'on model'`.
- **Runtime errors** throw a Swarm user error (`SwarmUserErrorException`). The generation stops and the UI shows the message with the line number and source text.
- **Warnings** go to the server log at warning level and never stop a generation. Examples: rounding a float into an `INT`, a reroute with no consumers, a literal list that looks like a link.
- After the patch finishes, FlyPatch **validates the graph**:
  - every link points to an existing node and a valid output index,
  - required inputs are present,
  - there are no cycles.

  Problems are reported as errors that name the patch line which created or modified the offending node, when known.

---

## 13. Integration with Swarm

- **Parameter:** `FlyPatch Script` is a multiline text parameter in a `FlyPatch` group. It is advanced and toggleable. It is saved in presets and image metadata like any other parameter.
- **Scope:** only generations built by Swarm's **workflow generator**. Workflows run from the Comfy Workflow tab bypass the generator and are not patched. This is stated in the parameter's description.
- **Execution:** the script is parsed once per distinct text, and the AST is cached by hash. Each hook used registers as a workflow generator step (or a model-gen step, for `every_model`) at the priorities in §15. A step does nothing when the script is empty or doesn't use that hook.
- **Object info:** class, input, output and model data comes from Swarm's cached ComfyUI `object_info`, merged across all running Comfy backends.

---

## 14. Cookbook

**Turn off the negative prompt for CFG-distilled models**
```
if $model.compat ~ "flux":
    on pre_sample:
        @negative = ConditioningZeroOut { conditioning: @negative }
```

**Change the model sampling shift (SD3 / Flux-style models)**
```
on model:
    @model = ModelSamplingSD3 { model: @model, shift: 3.0 }
```

**PAG and a model-only LoRA, in a chain**
```
on model:
    lora = LoraLoaderModelOnly { model: @model, lora_name: model("add-detail-xl"), strength_model: 0.6 }
    @model = PerturbedAttentionGuidance { model: lora, scale: 3 }
```

**Patch only the refiner model**
```
on every_model:
    if $load.type == "Refiner":
        @model = FreeU_V2 { model: @model, b1: 1.1, b2: 1.2, s1: 0.9, s2: 0.2 }
```

**Latent upscale and a second sampler pass before decode**
```
on post_sample:
    big = LatentUpscaleBy { samples: @latent, upscale_method: "bislerp", scale_by: 1.5 }
    @latent = SwarmKSampler {
        model: SwarmKSampler[first].model, positive: SwarmKSampler[first].positive,
        negative: SwarmKSampler[first].negative, latent_image: big,
        noise_seed: $seed + 1, steps: 12, cfg: $cfg,
        sampler_name: "dpmpp_2m", scheduler: "karras",
        start_at_step: 6, end_at_step: 10000,
        add_noise: "enable", return_with_leftover_noise: "disable",
    }
```

**Model upscale, then downscale (the "supersample" trick)**
```
on final_image:
    up = UpscaleModelLoader { model_name: model("4x-UltraSharp") }
    big = ImageUpscaleWithModel { upscale_model: up, image: @image }
    @image = ImageScaleBy { image: big, upscale_method: "lanczos", scale_by: 0.5 }
```

**Keep the pre-upscale image as an extra output**
```
on final_image:
    save @image as "before-upscale"
    @image = ImageSharpen { image: @image, sharpen_radius: 1, sigma: 0.5, alpha: 0.3 }
```

**Use a custom node with a quoted name, guarded by `require`**
```
require node "Image Film Grain"
on final_image:
    @image = "Image Film Grain" { image: @image, density: 0.6, intensity: 0.4, highlights: 1.0, supersample_factor: 4 }
```

**Tiled VAE decode everywhere, with a bigger tile size**
```
for dec in VAEDecode:
    tiled = VAEDecodeTiled { samples: dec.samples, vae: dec.vae, tile_size: 768, overlap: 64, temporal_size: 64, temporal_overlap: 8 }
    reroute dec -> tiled
```

**Sampler internals Swarm doesn't expose**
```
set SwarmKSampler(not new) { sigma_max: 14.6, sigma_min: 0.03, rho: 7 }
```

**Debugging**
```
on raw:
    dump SwarmKSampler
    log "nodes: " + count(*)
```

---

## 15. Implementation notes (non-normative)

Hook priorities against Swarm's current step list (`WorkflowGeneratorSteps.cs`). These must be re-checked whenever Swarm's step priorities change.

| Hook | Mechanism | Priority |
|---|---|---|
| `on model` | `AddStep` | `-14.5` (after main model loader `-15`, before base image `-9`) |
| `on every_model` | `AddModelGenStep` | `-2.5` (after Swarm's model-gen steps, last at `-3`); works on `g.LoadingModel/LoadingClip/LoadingVAE` |
| `on pre_sample` | `AddStep` | `-5.5` (after SAM2 masking `-5.7`, before sampler `-5`) |
| `on post_sample` | `AddStep` | `-4.9` (before refiner `-4`) |
| `on pre_decode` | `AddStep` | `0.5` (before VAE decode `1`) |
| `on image` | `AddStep` | `1.5` (before segment processing `5`) |
| `on final_image` | `AddStep` | `99` (before true final save `100`) |
| `on final` | `AddStep` | `150` (before post-cleanup `200`) |
| `on raw` | `AddStep` | `10000` |

Slot mapping:

- `@model/@clip/@vae` map to `g.CurrentModel/CurrentTextEnc/CurrentVae`.
- `@positive/@negative` map to `g.FinalPrompt/FinalNegativePrompt`.
- `@latent/@image/@media` map to `g.CurrentMedia` with `AsLatentImage`/`AsRawImage`.
- `@init_image` maps to `g.BasicInputImage`.
- `@mask` maps to `g.FinalMask`.

Other notes:

- **Skipped steps:** `SkipFurtherSteps` can stop the step loop early (for example, "just load model"). Hooks after that point don't run, which is the correct behaviour.
- **Video:** `on image`/`on final_image` see the current media, which may be a video or image batch. `@media` gives access without any type coercion.

---

## 16. Open questions

1. **Patch library.** Should there be a `use "name"` statement that includes saved patches from `Data/FlyPatch/*.flyp`, plus a dropdown parameter for picking saved patches? This is likely v2.
2. **Per-section patches.** Swarm supports `<segment>`/`<region>` prompt sections. Is it worth having hooks per section, or is `for` over samplers enough?
3. **Swarm param overrides.** Should a patch also be able to *set* Swarm parameters (`$steps = 30`) before generation? That would need a pre-generation hook rather than a workflow step.
4. **Bypass vs. Comfy's native bypass.** API-format workflows have no "bypass mode", so `bypass` rewires links. Is that enough for all common cases?
5. **Editor support.** Syntax highlighting and autocomplete (class, input and model names from `object_info`) in the textarea would make writing patches much easier. This is likely v2.
