# FlyPatch Language

A FlyPatch script (a *patch*) edits the ComfyUI workflow Swarm builds for a generation.

```
SwarmKSampler.cfg = 4.5                           # set an input
set SwarmKSampler { sigma_max: 14.6, rho: 7 }     # set several

on model:                                         # run at a build stage
    @model = new FreeU_V2 { model: @model, b1: 1.3, b2: 1.4, s1: 0.9, s2: 0.2 }

splice VAEDecode[last]:                           # insert nodes after an output
    new ImageSharpen { image: $in, sharpen_radius: 1, sigma: 0.5, alpha: 0.3 }

if $model.compat ~ "flux":
    SwarmKSampler.cfg = 1
```

- Existing nodes are found by class (*selectors*), never by Swarm's changing IDs.
- `new Class { ... }` creates a node. A class name without `new` always means existing nodes.
- `on hook:` runs at a build stage. `@slots` are Swarm's current model, image, etc.; assigning one makes later Swarm steps use it. Writing a slot is the only way a script changes what Swarm builds on (section 7).
- Graph statements outside `on` run on the finished workflow (`on raw`).

## 1. Syntax

- `#` starts a comment (outside strings).
- One statement per line. A line ending in `:` opens a block of further-indented lines. Spaces or tabs; don't mix them in one block.
- A statement continues across lines while `{`, `[` or `(` is open.
- Identifiers: `[A-Za-z_][A-Za-z0-9_]*`. Quote anything else: `new "Image Blend (WAS)" { ... }`, `"CR Upscale Image"."rescale_factor" = 2`.
- Keywords (case-sensitive):
  - reserved: `and or not true false null in elif else`
  - at statement start: `on set reroute splice remove bypass save if for require log fail param`
  - in place only: `new` (creating a node, or the filter `X(new)`), `after before as first last has from to between branch` (and the reserved `in`, also a filter: `X(in @model)`)

  Quote a class named like a keyword.

## 2. Values

| Kind | Examples / notes |
|---|---|
| Integer | `20`, `-3`, `0xFF`. 64-bit. |
| Float | `1.5`, `.5`, `1e-3` |
| String | `"a\n"`, `'a'` (escapes `\n \t \" \' \\`). `"""raw"""`: no escapes, multi-line, leading newline dropped. |
| Boolean, null | `true`, `false`, `null` |
| List | `[1, 2, 3]`, sent as a JSON array. A 2-item `["id", n]` is a Comfy link, so it warns. |
| Object | `{ x: 0, y: 0, width: 512, height: 512 }`, sent as a JSON object (keys may be quoted, so JSON works as is). Read a key with `box.x`. |
| New node | `new ImageSharpen { image: @image, alpha: 0.3 }` |
| Existing node(s) | `VAEDecode[last]`, `CLIPTextEncode(text ~ "cat")` (section 4) |
| Output / input | `loader.VAE`, `loader.2`, `dec.samples` |
| Name | anything bound with `name = ...` |
| Built-in, slot | `$steps`, `@model` (sections 7, 8) |

## 3. Nodes and names

### 3.1 Creating nodes

`new Class { input: value, ... }`

- Fields separated by `,` or newlines; trailing comma allowed.
- Omitted inputs take their default. A required input without one is an error.
- Unknown classes and inputs are errors, with suggestions.
- As a value it means its first output. `new Class { ... }.VAE` picks another.
- `Class { ... }` without `new` is an error: write `new` to create a node, or `set` to change existing ones.

### 3.2 `node.X`

Resolved in order:

1. number: output index (`loader.2`)
2. output name (`loader.VAE`)
3. output type: first output of it (`loader.CLIP`)
4. input name: the input's current value or link (`SwarmKSampler.model` = what feeds it)
5. output name or type, ignoring case (`decode.image`)

An exact match on both an output and an input is an error: write `node.out.X` or `node.in.X`. Exact case wins, so `lora.model` is the input, `lora.MODEL` the output.

Left of `=`, in `bypass node.X` and in `splice before node.X:`, `X` is always an input.

### 3.3 Names

```
up    = new UpscaleModelLoader { model_name: model("4x-UltraSharp") }
dec   = VAEDecode[last]
scale = $width / 1024
```

- Holds a node, an output or a value. A multi-match selector binds all matches; an optional no-match binds `null`.
- Global for the generation, usable by any block that runs later. Except:
  - names set in `on every_model` belong to that load,
  - `for` variables exist only in the loop,
  - `$in`, `$prev` exist only in `splice` blocks.
- Rebinding never deletes nodes.
- An unbound bare name is a class selector.

## 4. Selectors

Find existing nodes.

```
VAEDecode                     # class
"Image Blend (WAS)"           # quoted class
VAEDecode|VAEDecodeTiled      # either
"*Sampler*"                   # glob (quoted)
*                             # all nodes
id(9)                         # node ID (escape hatch)
```

A quoted string is a class pattern when followed by `{ . ( [ ? |` or where nodes are expected (`set`, `remove`, `for ... in`, `exists(...)`, ...); otherwise a string.

**Filters**, `X(a, b)` = `X(a)(b)` = both:

```
CLIPTextEncode(text ~ "cat")             # input value test
SwarmKSampler(steps > 10 and cfg < 3)
VAEDecode(from SwarmKSampler[last])      # takes an input from it
LoraLoader(to SwarmKSampler)             # feeds it
UNETLoader(in @model)                    # in its chain: it, or anything it's built on, at any depth
SwarmKSampler(has model_negative)        # input present
SwarmKSampler(new)                       # created by this patch (not new: by Swarm)
```

A bare input name in a filter is its value; a linked input compared to a value is false. What follows `from`, `to` and `in` is a node, output, slot, name or selector as anywhere else (a name there is never the filtered node's input), and matching nothing just makes the filter false.

`in` finds nodes by what they're for rather than where Swarm put them: `UNETLoader(in @model)` is the loader of the current model, wherever Swarm (or a script before) loaded others. Prefer it over `[first]` in build stages.

**Index:** `[first]`, `[last]`, `[0]`, `[-1]`. Counts Swarm's nodes as they were when the hook started, in build order (fixed IDs <100, then dynamic IDs), so `SwarmKSampler[first]` is the base sampler. Positions never shift within a hook: patch-created nodes aren't counted, and removed ones keep their place (selecting one matches nothing). `X(new)[0]` counts patch-created nodes instead, in creation order.

**Optional:** `Sel?` (no space): no match is a no-op, or `null` where one node is needed.

**Match count:**
- any number: `Sel.input =`, `set`, `remove`, `bypass`, `for`, `splice`, `count`, `exists`
- exactly one: outputs, `reroute`, slots, node fields. Several is an error suggesting `[first]`/`[last]`.

## 5. Statements

| Statement | Effect |
|---|---|
| `name = value` | bind a name |
| `@slot = value` | replace Swarm's current data (in a hook) |
| `Sel.input = value` | set an input on every match; `null` removes it |
| `set Sel { a: 1, b: 2 }` | set several inputs |
| `reroute old -> new` | move users of output `old` to `new` |
| `splice [after\|before] X:` | insert a node chain after an output / before an input; `splice after @slot:` builds a chain on a slot and writes the slot |
| `name = branch value:` | change copies of what `value` is built from, leaving the workflow as it is (section 5.9) |
| `remove Sel` | delete nodes nothing uses |
| `bypass Sel[.input]` | delete nodes, wiring users to an input |
| `save value [as "label"]` | add an extra output |
| `if` / `elif` / `else` | conditionals |
| `for name in Sel:` | loop over matches |
| `on hook:` | run at a hook (section 6) |
| `require node "A", "B" [from "url"]` / `require model_class "a"` / `require expr` | fail early if missing / the wrong kind of model / falsy |
| `log value` | log a value; nodes as JSON, `log *` the whole workflow |
| `fail "msg"` | stop the generation |
| `param name = default ...` | a script setting, shown as a control (top level) |

### 5.1 Setting inputs

```
SwarmKSampler.sigma_max = 14.6
dec.vae = loader.VAE                      # connect
SwarmKSampler.model_negative = null       # remove (default or disconnected)
VAEDecodeTiled?.tile_size = 768           # optional
set SwarmKSampler { sigma_max: 14.6, rho: 7 }
```

- No match is an error unless optional.
- Floats into integer inputs round, with a warning.
- Dropdown values must be valid choices; links must have a compatible type.
- Newer ComfyUI widgets take values too: colors (`color: "#ff0000"`) and objects, eg a crop region or a video trim:

```
crop = new ImageCropV2 { image: @image, crop_region: { x: 64, y: 0, width: 768, height: 1024 } }
box = crop.crop_region
crop.crop_region = { x: box.x + 32, y: box.y, width: box.width, height: box.height }
```

Some newer ComfyUI nodes have inputs that expand into several, named with dots. Quote those names:

```
up = new MinimaxH3LatentUpscaler3D { latent: $in, mode: "target dimensions", "mode.width": 1920, "mode.height": 1088 }
batch = new BatchImagesNode { "images.image0": first, "images.image1": second }
loras = new LoadLoraModel { model: @model, "loras.0.lora_name": model("detail"), "loras.0.strength": 0.6 }
```

- A dropdown whose choice brings its own inputs (`mode` above): only the chosen option's inputs (`mode.width`, ...) apply, and their defaults are filled in. When another option is chosen later, a dropdown value it doesn't have goes back to the default, with a warning.
- A growing list of inputs (`images.image0`, `images.image1`, ...): connect as many as needed; the first ones are usually required.
- Repeated rows (`loras.0.lora_name`, `loras.1.lora_name`, ...): fill in rows from `0`.

### 5.2 `reroute old -> new`

Relinks every input using output `old` to `new`, except on `new` and nodes upstream of it (no loops). So "build `new` from `old`, then reroute" works. Warns if nothing used `old`.

- It changes links in the workflow, not Swarm's current data. A slot can't be rerouted: to give it another value, write it (`@image = sharp`).
- In a build stage, `old` can't be what a slot holds: `reroute VAEDecode[last] -> sharp` in `on image` is an error, as Swarm's later steps would keep using the decode while its links had moved. Write the slot instead. For a slot the hook can't write (eg `@init_image`) it's a warning. In `on raw` there are no slots: everything is just links.

### 5.3 `splice`

```
splice VAEDecode[last].IMAGE:             # after: all users get the result
    sharp = new ImageSharpen { image: $in, sharpen_radius: 1, sigma: 0.5, alpha: 0.3 }
    new ImageScaleBy { image: $prev, upscale_method: "lanczos", scale_by: 1.5 }

splice SwarmKSampler[first].model:        # before: only this input gets it
    new PerturbedAttentionGuidance { model: $in, scale: 3 }

on image:
    splice after @image:                  # a slot: the chain's end becomes the slot
        new ImageSharpen { image: $in, sharpen_radius: 1, sigma: 0.5, alpha: 0.3 }
```

- Direction: a bare node (its first output), an output or a slot → after; an input → before. `after`/`before` force it; required when `X` is both.
- Each line creates a node (`new Class { ... }`), optionally named. The last line's output is the result.
- `$in`: the output (after) or the input's current value (before). `$prev`: previous line's result; `$in` on the first line.
- Built once per match.
- After a slot (`splice after @image:`), it's a slot write: `$in` is the slot's value and the chain's end becomes the slot, as `@image = ...` would. Nodes already using the old value keep it (in a build stage they come from earlier stages or model loads; eg two loads of the same model share Swarm's LoRA node, and each load's `every_model` patch stays its own). Inside a `branch`, where slots can't be written, it splices after the slot's value like after any output.
- After an output a slot holds, without naming the slot, it's an error in a build stage (section 5.2).

### 5.4 `remove`, `bypass`

```
remove PreviewImage?
bypass ImageSharpen               # users -> its matching input
bypass SomeNode.image             # users -> this input
```

- `remove` fails if a remaining node links to it.
- `bypass` wires each used output to the first connected input of the same type, or the given one; none fits is an error.
- Neither changes Swarm's current data. In `on raw` nothing of Swarm's is built afterwards, so anything can go.
- In a build stage (any `on` block but `on raw`), both only work on nodes the script made with `new` and hasn't given to Swarm through a slot. Swarm remembers its own nodes, and the ones it was given (`@image = sharp`, `splice after @image:`), to build on and reuse in later steps (eg the refiner reusing the model loader); so may other extensions. They'd link to one that's gone. To replace one, write the slot again and leave the old node unused (ComfyUI skips it); to take it out, do it in `on raw` or at the top level, where it's taken out for every step that uses it. Inside a `branch`, any node works, as the branch only changes copies.

### 5.5 `save`

```
save @image
save big as "upscaled"
```

Extra output through Swarm's save node. Latents decode with the current VAE. The label is informational only (no effect on image, file name or metadata).

### 5.6 `if`, `for`

```
if $model.compat ~ "flux":
    SwarmKSampler.cfg = 1
elif $model.compat == "stable-diffusion-xl-v1":
    on model:
        @model = new FreeU_V2 { model: @model, b1: 1.3, b2: 1.4, s1: 0.9, s2: 0.2 }
else:
    log "no tweaks for " + $model.compat

for dec in VAEDecode:
    splice dec:
        new ImageSharpen { image: $in, sharpen_radius: 1, sigma: 0.5, alpha: 0.2 }
```

- Falsy: `false`, `null`, `0`, `""`, empty list, selector with no match.
- Top-level `if` may contain `on` blocks; `on` blocks may contain `if` (evaluated when the hook runs, so it can test the graph).
- `for` collects matches first, in node order; nodes created in the loop aren't visited.

### 5.7 `require`, `log`, `fail`

```
require node "Image Blend (WAS)", "ColorMatch"
require model("4x-UltraSharp", folder: "upscale_models")
log "steps are " + $steps
log SwarmKSampler
log *
fail "This patch needs a refiner model"
```

Top-level `require` is checked before anything else runs.

`require node` can also name the node pack the nodes come from:

```
require node "Image Blend (WAS)", "Image Film Grain" from "https://github.com/WASasquatch/was-node-suite-comfyui"
```

- The source must be an `https://host/owner/repo` URL (a trailing `.git` or `/` is fine).
- When those nodes are missing, the editor's messages and the FlyPatch group list them with a link to the repository.
- Trusted packs also get an **Install** button: the ones FlyPatch lists in `TrustedNodePacks.cs`, and any other pack Swarm or an extension can install. It's Swarm's own installer: it asks first, clones the pack, installs its requirements and restarts the ComfyUI backends. It needs Swarm's *Install New Features* permission and a ComfyUI backend that Swarm starts itself (Self-Start).
- Install any other pack by hand, and any pack for a remote ComfyUI: clone it into ComfyUI's `custom_nodes` folder, install its requirements if it has a `requirements.txt`, and restart ComfyUI. Only install packs you trust: they run third-party code.
- If the nodes are still missing after installing, the server log says why (often a missing Python package).
- Nodes without a source are still listed, with a hint to install their pack by hand (eg with ComfyUI-Manager).
- For models a script needs, give `model(...)` a list of names and a `from:` link (section 10): missing ones are listed the same way, with a Download button.

`require model_class` says which kinds of model a script is for:

```
require model_class "minimax-h3"
require model_class "flux-1", "flux-2"
```

- Each name is a model family (`$model.compat`, eg `minimax-h3`, `flux-1`) or an exact architecture (`$model.class`, eg `flux-1-dev`). Any one of them will do. Case doesn't matter, and `*` matches anything (`"stable-diffusion-xl*"`).
- It's checked before anything else in the script, wherever the line is. With another kind of model selected, the generation stops: `this script is for 'minimax-h3' models, but the selected model 'x' is Flux.1 Dev ('flux-1')`.
- The FlyPatch group shows the same message as soon as the selected model doesn't fit, next to missing nodes and models. The editor's preview shows it as its error.
- Write the names as plain quoted text, so the check works without running the script.

### 5.8 `param`

```
param strength = 0.6 between 0 and 1          # Blend strength
param method = "lanczos" in ["lanczos", "bilinear"] as "Upscale method"
param tiled = false
param upscaler = "" in UpscaleModelLoader.model_name
```

- Declares a setting, read as a plain name (`strength`). Top level only.
- Default: a number, string or boolean literal. `between low and high` gives a range (numbers only); `in [...]` a list of choices. A trailing comment is its description.
- `in Node.input` offers the choices of that node input's dropdown, eg the installed models (text default only; quote names with spaces: `in "Some Node"."some input"`). The list comes from Swarm's copy of ComfyUI's lists, so new files show up after Swarm's refresh. It's only an offer: any other value given in a prompt tag, a preset or the settings works too, and is up to the script. Without the node (or the permission to see ComfyUI's node info), the control is a text box.
- Each `param` gets a control with its script in the FlyPatch group (slider, dropdown, checkbox or box). The script keeps its defaults: values you change go into the **FlyPatch Settings** parameter as `name=value`, separated by commas (eg `strength=0.8, method=bilinear`; quote a value that has commas). Only values that differ from the default are kept there, and it shows in image metadata.
- Picking another script in the group clears the settings. Settings for names the script has no `param` for are ignored with a warning (the group shows them too).
- Presets can hold FlyPatch Settings on its own. Swarm starts it as `{value} ...` in the preset dialog: `{value}` stands for the current settings, so `{value} strength=0.9` changes only `strength` and keeps the rest; without `{value}` the preset replaces all of them. The FlyPatch Script, its name and the prompt scripts start with `{value}` too, like every text parameter: remove it when you tick one of those, or the preset adds a second script to the current one instead of replacing it. A preset that holds only FlyPatch Script Name uses the saved script of that name.
- The editor's preview uses the script's current settings too, so it matches what generates.

**Several scripts.** **+ Add script** in the FlyPatch group adds another script, which runs after the ones above it and works on what they did (each with its own settings, and its own name in error messages). **Remove** takes one out; a script set to **None** stays in the list and does nothing. The small arrows next to Remove change the order.

- They're kept in the same parameters, entry by entry: FlyPatch Script holds the scripts, FlyPatch Script Name their names and FlyPatch Settings their settings, separated by a line holding only an ASCII record separator (U+001E, invisible in most places). A record separator or escape (U+001B) inside a script gets an escape in front. One script is stored exactly as before, so presets and images from before keep working.
- Image info lists the scripts under their names.
- With several scripts, a `{value} strength=0.9` settings preset adds to the last script's settings.
- The editor previews the script you're editing on its own (with its settings), not the ones above it.
- The control's label is the name made readable (`upscale_factor` and `upscaleFactor` both show as "Upscale factor"), or the text after `as`. The label is only for the control: scripts and prompt tags still use the name.
- A prompt tag can set them for one run of a saved script: `<flypatch[strength=0.8, method=bilinear]:blend>` (see section 12). Values are checked against the range and choices.

### 5.9 `branch`

```
on pre_sample:
    @model = branch @model:
        splice after UNETLoader(in @model):
            new LoraLoaderModelOnly { model: $in, lora_name: model("turbo"), strength_model: 1 }
```

Changes a copy of what a value is built from, for one use, without changing it for the rest of the workflow. Above, the main sampler gets the model with a LoRA right after the loader (under the user's LoRAs), while everything else keeps the model as Swarm built it.

- The block runs like any other: selectors, `set`, `splice`, `bypass`, ... all work, on any node. Afterwards, every node the value is built from that the block changed, or that is built on one it changed or created, becomes a copy with the change, and the original goes back to how it was. The result is the value's copy (or, after `splice after` the value itself, the end of the splice).
- Nodes the block didn't change stay shared, eg the model loader, so nothing loads twice.
- The rest of the workflow is put back as it was, so the block only affects the branch. Swarm's current data doesn't change inside it: slots can't be written there (write the result to the slot instead), and naming one (`splice after @model:`) only moves the branch's result.
- Only as the value of `name =` or `@slot =`. A variable named `branch` still works elsewhere.


## 6. Hooks

Run in this order:

| Hook | When | Read | Write |
|---|---|---|---|
| `model` | base model and LoRAs loaded | `@model @clip @vae` | same |
| `every_model` | inside every model load (base, refiner, video, ...) | `@model @clip @vae` | same |
| `pre_sample` | before the main sampler | `@model @clip @vae @positive @negative @latent @init_image @mask` | `@model @positive @negative @latent` |
| `post_sample` | after the main sampler, before the refiner | `@latent @audio @sampled @model @vae @positive @negative` | `@latent @audio` |
| `pre_decode` | before the main VAE decode | `@latent @audio @sampled @vae` | `@latent @audio @vae` |
| `image` | after the main decode | `@image @audio @sampled @vae @init_image @mask` | `@image @audio` |
| `final_image` | before the final save | `@media @image @audio @sampled @vae` | `@media @image @audio` |
| `raw` | the finished workflow, after all of Swarm's steps (where top-level code runs) | none | none |

- Any number of `on` blocks, same hook repeatable. Same-hook blocks run in source order.
- A model written to `@model` in `pre_sample` is for the main sampler only: from `post_sample` on, `@model` is the model as it was before `pre_sample` again, so refines and the refiner use the user's model. Patch the model for everything in `model`.
- `every_model` runs once per distinct load (Swarm caches loads). `$load.type` tells which.
- `model` patches only the base model's slots. A refiner reusing the base model reloads it from cache unpatched; use `every_model` for that.
- If Swarm stops early (eg "just load model"), later hooks don't run.

**Plan pass.** Before Swarm builds anything, top-level statements are planned:
- `on` blocks are scheduled.
- Top-level `if` is decided now, from built-ins only (no nodes or slots yet). To test the graph, put the `if` inside an `on`.
- `name =`, `require`, `log`, `fail` run now unless they touch the graph.
- Everything else is deferred to `on raw`, in source order with explicit `on raw` blocks.

## 7. Slots (`@`)

| Slot | Meaning |
|---|---|
| `@model`, `@clip`, `@vae` | current model, text encoder, VAE |
| `@positive`, `@negative` | conditioning into the main sampler |
| `@latent`, `@image` | current media as latent / image, converted with the VAE as needed |
| `@audio` | the audio that goes with the current video (an audio latent before the decode, audio after it), or `null` |
| `@sampled` | the latent the main sampler returned, read like `@latent`; read-only. `@latent == @sampled` tells whether a script changed the latents since |
| `@media` | current media as-is (image, video, latent, ...) |
| `@init_image`, `@mask` | user's init image and mask; read-only |

- `@image`, `@latent`, `@media` are one piece of Swarm's data: the current media. Reading converts (each conversion added once); writing sets media and type; video stays video. `@media` never converts.
- Models with joint audio and video latents (eg MiniMax H3) carry both in one latent right after sampling. `@latent` is its video part and `@audio` its audio part; writing one keeps the other.
- An unset slot reads `null`.
- Writes are type-checked (`@model` needs `MODEL`, `@positive` `CONDITIONING`, ...).

**Slots are the contract with Swarm.** Swarm builds each step on its current data, which is what the slots read. A script changes that data only by writing a slot: `@slot = ...`, or `splice after @slot:` for a chain. Everything else (`set`, `reroute` and `splice` on nodes, `bypass`, `remove`) changes nodes and links in the workflow, never which outputs Swarm builds on next, so:

- Moving the links of an output a slot holds, without naming the slot, is an error in a build stage (a warning for a slot the hook can't write): Swarm would keep building on the old output.
- A node the script puts in a slot is Swarm's from then on, for Swarm and for other extensions: it can't be removed or bypassed before `on raw` (section 5.4).
- Swarm's other internal data, which has no slot (eg the mask crop it puts back over the image), stays as Swarm made it. To change what's built from it, work on the finished workflow in `on raw`.

## 8. Built-ins (`$`)

Read-only.

| Built-in | Value |
|---|---|
| `$seed $steps $cfg $width $height` | main parameters |
| `$prompt`, `$negative` | prompt texts |
| `$model.name`, `.class`, `.compat` | main model file, architecture (`flux-1-dev`), family (`flux-1`) |
| `$param.<id>` | any Swarm parameter (`null` if unset), eg `$param.refinerupscale` |
| `$load.type` | in `every_model`: `"Base"`, `"Refiner"`, ... |
| `$features` | backend feature flags (list) |
| `$in`, `$prev` | in `splice` (section 5.3) |

## 9. Expressions and functions

- Arithmetic `+ - * / // %`: integers stay integers unless a float or `/` is involved; `//` floors.
- `+` concatenates if either side is a string.
- Comparison `== != < <= > >=`; `a ~ b` contains (ignores case); `a ~= "regex"`.
- Logic `and or not`, grouping `( )`.
- Precedence, high to low: unary `- not`, `* / // %`, `+ -`, comparisons, `and`, `or`.
- Limits, far above what scripts normally need. Going past one stops the generation with an error:
  - an expression evaluates at most 200 levels deep (a chain like `a + b + c` counts one per operator; split longer ones up with names), and lists and objects nest at most 50 deep;
  - a generation's scripts run at most 10 seconds, all together;
  - a script is at most 1 million characters long and creates at most 2,000 nodes;
  - a text or list a script builds holds about 10 million characters at most (a list item counts 40 and its text), and all that a generation's scripts build, write into nodes and log about 100 million.

| Function | Result |
|---|---|
| `min max abs` | numbers |
| `round(x[, digits])`, `floor`, `ceil` | rounded (integer without `digits`) |
| `int float str lower upper` | conversions |
| `exists(sel)`, `count(sel)` | whether / how many match; never errors |
| `has_node("Class")` | class installed |
| `model(...)`, `has_model(...)` | model file lookup (section 10) |

## 10. Model lookup

Model inputs need ComfyUI's exact relative path (`upscale\4x-UltraSharp.pth`). `model()` finds it from a loose name.

```
model("4x-UltraSharp")                    # searches the target input's dropdown
model("*UltraSharp*")                     # glob
model("upscale/4x-UltraSharp.pth")        # exact path, either slash
model("detail", folder: "loras")          # a model folder (needed outside an input)
model("detail", any: true)                # best of several matches
has_model("4x-UltraSharp", folder: "upscale_models")
```

- As an input value: searches that input's dropdown (works for custom nodes). Otherwise, or as fallback with `folder:`, searches that folder, read fresh.
- `folder:` is a model folder (`loras`, `checkpoints`, `upscale_models`, ...), optionally with a subfolder: `folder: "loras/Civit/MiniMax_H3"` searches only in there (and deeper). The result is still the path from the model folder, as ComfyUI expects. Folder names may hold letters, digits, `_`, `-`, spaces and `/` (no `..` or drive paths).
- Names are paths from the model folder, with or without the extension. A plain name matches a file in any subfolder; a name with folders (`speedup/pi_h3_2step_dwd_adapter_int8_convrot`) only matches a file in a folder of that name.
- First rule with a hit wins: exact path; path without extension; file name (or the folders and file name you gave); glob; file name contains; path contains. Ignores case and slash direction.
- Wildcards: `*` stands for any run of characters (including none, and including `/`), `?` for exactly one character. A glob matches the whole path, or its end starting at any folder: `pi_h3*`, `speedup/pi_h3*` and `Civit/*/pi_h3*` all find `Civit/MiniMax_H3/speedup/pi_h3_2step_dwd_adapter_int8_convrot.safetensors`. Without a `*` at the end, the extension has to be matched too (`pi_h3*.safetensors`), so most globs end in `*`.
- Several matches: error listing them, unless `any: true` (shortest path). None: error with close names. `has_model` returns `false` instead.
- Models the user's role doesn't allow (Swarm's model whitelist and blacklist) are treated as not installed.

A list of names is tried in order, so a script can prefer one variant and still take any other. `from:` says where to get the model:

```
adapter = model([
    "pi_h3_2step_dwd_adapter_int8_convrot",
    "pi_h3_2step_dwd_adapter*",
], folder: "loras", from: "https://huggingface.co/Lakonik/pi-H3/resolve/main/pi_h3_2step_dwd_adapter_int8_convrot.safetensors")

splice after UNETLoader[first]:
    new "Load LakonLab Adapter" { model: $in, adapter_name: adapter, adapter_strength: 1 }
```

- The first name with a match wins. A name that matches several files takes the shortest path, since the list already says any of them will do.
- Entries can have folders too, eg prefer your own copy with `["my_loras/pi_h3_2step*", "pi_h3_2step_dwd_adapter*"]`.
- A missing model's error names the `from:` link.
- Before anything runs, the editor and the FlyPatch group list the models a script asks for that aren't installed, with the names it looks for and the `from:` link. This works for `model(...)` calls whose names are written out, as a node input's value (`new X { input: model(...) }`, `X.input = model(...)`) or with `folder:`.
- When `from:` links straight to a `.safetensors` or `.gguf` file and `folder:` is one Swarm downloads into (`loras`, `checkpoints`, `diffusion_models`, `vae`, `embeddings`, `controlnet`, `clip`, `text_encoders`, `clip_vision`), they also offer a **Download** button. It uses Swarm's model downloader (needs the Download Models permission) and saves the file under its name from the link, in the subfolder `folder:` names, if any (not for subfolder names with spaces, which Swarm's downloader would change). Hugging Face page links (`/blob/`) are turned into download links.

## 11. Errors

- Parse errors stop the generation before anything runs: `FlyPatch line 12, col 9: expected ':' after 'on model'`.
- Runtime errors stop it, citing line and source.
- Warnings (rounding, unused reroute, link-like list) never stop it.
- After `raw`, if anything changed, the graph is checked; errors name the patch line:
  - links on created or changed nodes point at real outputs,
  - nothing links to removed nodes,
  - required inputs present on created or changed nodes: a missing setting that has a default gets it (eg one Swarm leaves out); one without a default is an error if the patch created the node or removed the input, and otherwise stays left out as the workflow had it,
  - no loops.
- Without a local ComfyUI backend, names can't be checked: outputs need indexes (`.0`) and `model()` needs `folder:`.

## 12. Prompt tags

A saved script can also run from the prompt, with Swarm's tag syntax:

- `<flypatch:upscale/supersample>` runs the saved script `upscale/supersample` on this generation. The tag itself is removed from the prompt.
- `<flypatch[strength=0.8, method=bilinear]:blend>` also sets some of its `param`s (`name=value`, separated by commas; quote a value that has commas, eg `label="a, b"`). Unknown names give a warning.
- Other tags work inside: `<flypatch:<wildcard:patches>>`.
- Works without turning the FlyPatch group on. It needs the same permission as the FlyPatch Script parameter.

How it runs:

- Each tag's script runs on its own (its own names and settings), in prompt order, before the FlyPatch group's scripts, which build on them. The same script can be tagged twice.
- Errors name the script: `FlyPatch 'blend' (from the prompt) line 3: ...`.
- In the editor, prompt-tag scripts are part of Swarm's workflow: the preview's Original and Patched views both include them.

Where the text comes from:

- The scripts a prompt ran are kept, with their whole text, in the FlyPatch Prompt Scripts parameter, which goes into the image's metadata.
- Tags use those kept texts before the saved scripts. Reusing an image's parameters therefore runs the same scripts, even on a server where they aren't saved or have changed since.
- The FlyPatch group lists the kept scripts while it holds any; its **Use saved scripts** button clears them, so the tags use the saved scripts again.
- The kept copies belong to the FlyPatch group, so they're only used while the group is on. Reusing parameters turns it on.
- A tag whose script is neither kept nor saved is ignored, with a warning.

## 13. Recipes

```
# Zero the negative for CFG-distilled models
if $model.compat ~ "flux":
    on pre_sample:
        @negative = new ConditioningZeroOut { conditioning: @negative }
```

```
# Model sampling shift
on model:
    @model = new ModelSamplingSD3 { model: @model, shift: 3.0 }
```

```
# Model-only LoRA, then PAG
on model:
    lora = new LoraLoaderModelOnly { model: @model, lora_name: model("add-detail-xl"), strength_model: 0.6 }
    @model = new PerturbedAttentionGuidance { model: lora, scale: 3 }
```

```
# Refiner only
on every_model:
    if $load.type == "Refiner":
        @model = new FreeU_V2 { model: @model, b1: 1.1, b2: 1.2, s1: 0.9, s2: 0.2 }
```

```
# Latent upscale + second pass (hires fix)
on post_sample:
    big = new LatentUpscaleBy { samples: @latent, upscale_method: "bislerp", scale_by: 1.5 }
    @latent = new SwarmKSampler {
        model: @model, positive: @positive, negative: @negative, latent_image: big,
        noise_seed: $seed + 1, steps: $steps, cfg: $cfg,
        sampler_name: "euler", scheduler: "normal",
        start_at_step: $steps // 2, end_at_step: 10000,
        add_noise: "enable", return_with_leftover_noise: "disable",
    }
```

```
# Supersample: upscale 4x, scale down 2x, keep the original too
on final_image:
    save @image as "before upscale"
    up = new UpscaleModelLoader { model_name: model("4x-UltraSharp") }
    big = new ImageUpscaleWithModel { upscale_model: up, image: @image }
    @image = new ImageScaleBy { image: big, upscale_method: "lanczos", scale_by: 0.5 }
```

```
# Custom node, guarded
require node "Image Film Grain"
on final_image:
    @image = new "Image Film Grain" { image: @image, density: 0.6, intensity: 0.4, highlights: 1.0, supersample_factor: 4 }
```

```
# Tiled VAE decode everywhere
for dec in VAEDecode:
    tiled = new VAEDecodeTiled { samples: dec.samples, vae: dec.vae, tile_size: 768, overlap: 64 }
    reroute dec -> tiled
```

```
# Sampler internals Swarm doesn't expose
set SwarmKSampler(not new) { sigma_max: 14.6, sigma_min: 0.03, rho: 7 }
```

```
# Debugging
log SwarmKSampler
log "nodes: " + count(*)
```

## 14. Writing scripts that stack

The FlyPatch group can run several scripts in a row (after any prompt-tag scripts). At each build stage, every script runs its part for that stage, top to bottom, all on the same workflow. Each script keeps its own names and settings. A script that adds processing to the model, the latents or the output works with whatever the scripts above it made if it follows these rules:

1. **Change things at the stage where they belong, through its slot, building on the current value.** Read the slot, add your nodes, write the slot:
   - model patches for everything: `on model:` with `@model`;
   - model patches for the main sampler only (eg a distillation LoRA for few steps): `on pre_sample:` with `@model`, so scripts that refine afterwards get the user's model. Use a `branch` when the patch has to go into the chain rather than on top of it (eg right after the loader);
   - latent work after sampling (upscale, refine): `on post_sample:` with `@latent` (and `@audio` for video with sound);
   - swapping the decoder or processing the image: `on image:` / `on final_image:` with `@image`. A decoder that only works on its own sampler's output checks `@latent == @sampled` first, and otherwise leaves Swarm's decode in place.
2. **Don't look up Swarm's nodes by class when a slot exists.** A line like `VAEDecodeTiled[last].samples = ...` at the end sees whatever earlier scripts left, and fails when one of them replaced that node. When there's no slot (eg a sampler setting), do it in that stage's `on` block, and use `?` if another script might have replaced the node.
3. **Replace by writing the slot, not by removing nodes.** ComfyUI skips nodes whose output isn't used, so a replaced decoder or sampler can simply stay. Removing it breaks the scripts after you that look for it (and in build stages, Swarm's own nodes, and the ones scripts gave it, can't be removed at all, see section 5.4). Don't splice into Swarm's own chains for a change only you need: that changes them for every script after you too. Change a `branch` instead.
4. **Build on current values**, eg multiply the existing size, instead of assuming Swarm's defaults.
5. **Keep the audio with the video.** For models with joint audio and video latents, split and join them around your nodes and write back both `@latent` and `@audio`.
6. **One job per script. If where it goes in the list matters, say so in the description**, eg "put image-stage scripts below it".
7. **Try it combined.** The editor previews one script on its own; generate with the scripts you mean it to stack with.

A latent upscale that stacks, whatever ran before it:

```
on post_sample:
    @latent = new LatentUpscaleBy { samples: @latent, upscale_method: "bislerp", scale_by: 1.5 }
```
