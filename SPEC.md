# FlyPatch Language

**Status:** v0.1, implemented. Details may still change.

FlyPatch is a SwarmUI extension that lets you change the ComfyUI workflow Swarm builds for a generation. You write a short script (a *patch*) in the **FlyPatch Script** parameter. While Swarm builds the workflow, the patch can tweak values, add or remove nodes, and splice in extra processing.

**How to read this document:** [Part 1](#part-1-quick-guide) (sections 1–5) is a quick guide that gives you the gist of the language. [Part 2](#part-2-reference) (sections 6–15) is the reference, with all the precise rules. Read it when you need to know exactly how something behaves.

---

# Part 1: Quick guide

## 1. The language at a glance

```
# Comments start with '#'. One statement per line; a line ending in ':' opens an indented block.

# Change inputs on nodes Swarm created (even ones Swarm has no parameter for)
SwarmKSampler[first].cfg = 4.5
set SwarmKSampler { sigma_max: 14.6, rho: 7 }

# Create a node: ClassName { input: value, ... }
loader = UpscaleModelLoader { model_name: model("4x-UltraSharp") }

# Run code at a specific point in Swarm's build, and replace what Swarm builds on (@slots)
on model:
    @model = FreeU_V2 { model: @model, b1: 1.3, b2: 1.4, s1: 0.9, s2: 0.2 }

on final_image:
    big = ImageUpscaleWithModel { upscale_model: loader, image: @image }
    @image = ImageScaleBy { image: big, upscale_method: "lanczos", scale_by: 0.5 }

# Insert a chain of nodes after an existing output
splice VAEDecode[last]:
    ImageSharpen { image: $in, sharpen_radius: 1, sigma: 0.5, alpha: 0.3 }

# Flow control
if $model.compat ~ "flux":
    SwarmKSampler.cfg = 1

for dec in VAEDecode:
    tiled = VAEDecodeTiled { samples: dec.samples, vae: dec.vae, tile_size: 768 }
    reroute dec -> tiled
```

The main ideas:

- **Nodes are found by class, not by ID.** `VAEDecode` means "the VAEDecode node(s)". `VAEDecode[last]` picks the last one, and `CLIPTextEncode(text ~ "cat")` filters by input value. Swarm's node IDs change from one generation to the next, so patches never need them.
- **`Class { ... }` creates a node.** `name = ...` gives it a name for later lines.
- **`node.thing`** is an output of the node (`loader.VAE`) or, failing that, the current value of one of its inputs (`dec.samples`).
- **`Node.input = value` changes an input** on every matching node; `set Node { a: 1, b: 2 }` changes several at once, and `= null` removes an input.
- **`on <hook>:` blocks** run at a fixed point while Swarm builds the workflow. Inside them, **slots** (`@model`, `@image`, ...) are Swarm's own "current model", "current image", and so on. Assign a slot and every later Swarm step builds on your version.
- **Statements outside any `on` block** run at the end, on the finished graph. A simple input tweak needs no `on` block.

## 2. Values

| Kind | Examples |
|---|---|
| Numbers | `20`, `-3`, `1.5`, `1e-3`, `0xFF` |
| Strings | `"text"`, `'text'`, `"""multi-line text"""` |
| Booleans, null | `true`, `false`, `null` (assigning `null` to an input removes it) |
| Lists | `[1, 2, 3]` |
| New node | `ImageSharpen { image: @image, alpha: 0.3 }`, `"Image Blend (WAS)" { ... }` (quote odd class names) |
| Existing node(s) | `VAEDecode`, `VAEDecode[last]`, `VAEDecode?` (optional), `CLIPTextEncode(text ~ "cat")` |
| Output / input | `loader.VAE`, `loader.2`, `dec.samples` |
| Names | `loader`, `big` (anything you assigned with `name = ...`) |
| Built-ins / slots | `$steps`, `$model.compat`, `@model`, `@image` (see section 3) |
| Expressions | `$width / 1024`, `$seed + 1`, `"a" + "b"`, `$cfg > 5 and not $prompt ~ "photo"` |
| Model files | `model("4x-UltraSharp")`, `model("detail", folder: "loras")` (finds the exact file name ComfyUI expects) |

Operators: `+ - * / // %`, `== != < <= > >=`, `~` (contains, ignores case), `~=` (regex), `and or not`.
Functions: `min max round floor ceil abs int float str lower upper`, `exists(sel)`, `count(sel)`, `model(...)`, `has_model(...)`, `has_node("Class")`.

## 3. Built-ins (`$`) and slots (`@`)

**Built-ins** are read-only values from the generation:

| Built-in | Value |
|---|---|
| `$seed`, `$steps`, `$cfg`, `$width`, `$height` | The main generation parameters |
| `$prompt`, `$negative` | Prompt texts |
| `$model.name`, `$model.class`, `$model.compat` | The main model's file, architecture (`flux-1-dev`), family (`flux-1`) |
| `$param.<id>` | Any Swarm parameter by ID, eg `$param.refinerupscale` (`null` if not set) |
| `$load.type` | In `on every_model`: which model is loading (`"Base"`, `"Refiner"`, ...) |
| `$features` | The backend's feature flags (a list) |
| `$in`, `$prev` | In `splice` blocks: the original value, and the previous line's result |

**Slots** are Swarm's "current" data at a hook. Reading one gives you that output. Assigning one makes Swarm's later steps use your value instead:

| Slot | Meaning |
|---|---|
| `@model`, `@clip`, `@vae` | The current model, text encoder and VAE |
| `@positive`, `@negative` | The prompt conditioning going into the main sampler |
| `@latent`, `@image` | The current media as a latent or as an image (converted with the VAE as needed) |
| `@media` | The current media as-is (image, video, latent, ...) |
| `@init_image`, `@mask` | The user's init image and mask (read-only, `null` if none) |

## 4. Hooks (`on` blocks)

Hooks run in this order. Each hook can read and write the slots shown for it:

| Hook | Runs | Read | Write |
|---|---|---|---|
| `on model` | After the base model (and LoRAs) loads | `@model @clip @vae` | same |
| `on every_model` | Inside *every* model load: base, refiner, video, ... | `@model @clip @vae` | same |
| `on pre_sample` | Right before the main sampler | `@model @clip @vae @positive @negative @latent @init_image @mask` | `@model @positive @negative @latent` |
| `on post_sample` | Right after the main sampler, before the refiner | `@latent @model @vae @positive @negative` | `@latent` |
| `on pre_decode` | Before the main VAE decode | `@latent @vae` | `@latent @vae` |
| `on image` | Right after the main decode | `@image @vae @init_image @mask` | `@image` |
| `on final_image` | Right before the final save | `@media @image @vae` | `@media @image` |
| `on final` | After the save node exists (graph only) | none | none |
| `on raw` | After everything, including Swarm's cleanup | none | none |

Statements outside any `on` block run as part of `on final`.

## 5. Statements and flow control

| Statement | What it does |
|---|---|
| `name = value` | Names a node, output or value for later lines |
| `@slot = value` | Replaces Swarm's current model / image / ... (inside a hook) |
| `Sel.input = value` | Sets an input on every matching node (`null` removes it) |
| `set Sel { a: 1, b: 2 }` | Sets several inputs at once |
| `reroute old -> new` | Moves everything that used output `old` over to `new` |
| `splice Sel.output:` / `splice Sel.input:` | Inserts a chain of nodes after an output or before an input (block lines use `$in`, `$prev`) |
| `remove Sel` | Deletes nodes (only if nothing still uses them) |
| `bypass Sel` / `bypass Sel.input` | Deletes nodes, connecting their users straight to their (matching or given) input |
| `save value [as "label"]` | Adds an extra output image |
| `if cond:` / `elif cond:` / `else:` | Conditional blocks |
| `for name in Sel:` | Runs the block once per matching node |
| `on hook:` | Runs the block at that hook (section 4) |
| `require node "A", "B"` / `require expr` | Fails early with a clear message if something is missing |
| `log value` / `fail "message"` | Debug output (nodes are logged as JSON, `log *` logs the whole workflow), or stop the generation with an error |

That's the whole language. Part 2 has the exact rules, and section 14 has ready-made recipes.

---

# Part 2: Reference

## 6. Syntax details

- **Comments:** `#` to the end of the line, except inside strings.
- **Blocks:** a line ending in `:` opens a block made of the following lines indented further. Spaces or tabs both work, but don't mix them within a block. Blank and comment-only lines are ignored.
- **Line continuation:** a statement continues over several lines while a `{`, `[` or `(` is open, so node literals can be written vertically.
- **Identifiers:** `[A-Za-z_][A-Za-z0-9_]*`. Names that aren't valid identifiers (common in custom node packs) can be quoted: `"Image Blend (WAS)" { ... }`, `"CR Upscale Image"."rescale_factor" = 2`.
- **Keywords** (case-sensitive):
  - Always reserved: `and or not true false null in elif else`.
  - Only at the start of a statement: `on set reroute splice remove bypass save if for require log fail`.
  - Only in their spot: `after before as first last`, and the filter words `new has from to`.

  A class whose name collides with a keyword must be quoted.

**Literals in detail:**

| Kind | Notes |
|---|---|
| Integer | 64-bit (seeds may need the full range). `0x` for hex. |
| Float | `1.5`, `.5`, `1e-3` |
| String | `"..."` or `'...'` with escapes `\n \t \" \' \\`. `"""..."""` is raw (no escapes) and can span lines; a leading newline is dropped. |
| List | Passed through as a JSON array. **Caution:** in Comfy's API format a two-element `["id", n]` list *is* a link, so a literal list that looks like one gives a warning. |

## 7. Nodes, outputs and names

### 7.1 The workflow

FlyPatch works on Swarm's generated workflow in ComfyUI **API format**: a map of `node id → { class_type, inputs }`. An input holds either a value (a widget value) or a **link** `[source_node_id, output_index]`.

### 7.2 Node literals

`Class { input: value, ... }` creates a node.

- Fields are separated by `,` or new lines. A trailing comma is fine.
- Inputs you leave out take their default, if they have one. A **required** input with no default is an error.
- Unknown classes and inputs are errors, with suggestions, eg `did you mean 'sharpen_radius'?`. A missing class usually means a custom node pack isn't installed.
- Used as a value, a node literal means its **first output**. `Class { ... }.VAE` picks another one.

### 7.3 `node.X`: outputs and inputs

In a value position, `node.X` is resolved in this order:

1. A number: the output at that index (`loader.2`).
2. An **output name**: that output (`loader.VAE`).
3. An **output type**: the first output of that type (`loader.CLIP`).
4. An **input name**: the input's *current value*, either a value or the link it holds. So `SwarmKSampler.model` means "whatever feeds the sampler's model input".
5. An output name or type, ignoring case (`decode.image`).

If `X` exactly matches both an output and an input, it's an error; write `node.out.X` or `node.in.X`. Since exact case is tried first, `lora.model` is the input and `lora.MODEL` the output.

On the left of `=`, in `bypass node.X` and in `splice before node.X:`, `node.X` always means **input** `X`. In `splice node.X:` without a direction, `X` is looked up as an input or an output (section 9.3).

### 7.4 Names

```
up    = UpscaleModelLoader { model_name: model("4x-UltraSharp") }   # a new node
dec   = VAEDecode[last]                                             # an existing node
scale = $width / 1024                                               # a plain value
```

- A name holds a node, an output, or a plain value. If a selector matches several nodes, the name holds all of them (usable with `set`, `for`, ...). If an optional selector matches nothing, the name is `null`.
- Names are **global for the generation**. A name set in one block can be used by any block that runs **later**; using it earlier fails with "unknown name or node class". The exceptions:
  - names set inside `on every_model` belong to that model load only,
  - `for` loop variables only exist inside the loop,
  - `$in` and `$prev` only exist inside `splice` blocks.
- Reassigning a name just rebinds it. Nodes it pointed at stay in the workflow.
- A bare name with no variable behind it is a class selector (`VAEDecode`).

### 7.5 Patch-created nodes

FlyPatch keeps track of the nodes your patch created. The `new` selector filter finds them, and `reroute` never wires them into a loop.

## 8. Hooks and slots in detail

### 8.1 Top-level statements (the plan pass)

At the very start of each generation, before Swarm builds anything, FlyPatch makes a pass over the top-level statements:

- `on` blocks are scheduled into their hooks.
- Top-level `if` conditions are decided now, and the chosen branch is planned the same way. These conditions can use built-ins (`$model.compat`, `$param.x`, ...) but **not** nodes or slots, because the workflow doesn't exist yet. To test the graph, put the `if` inside an `on` block.
- `name = value`, `require`, `log` and `fail` run right away if they don't touch the graph. Otherwise they're deferred to `on final`.
- Everything else (`set`, `splice`, `reroute`, `for`, ...) is deferred to `on final`.

Deferred statements and explicit `on final` blocks run in source order.

### 8.2 Hook ordering

- A patch can have any number of `on` blocks, including the same hook more than once. They run in hook order (the table in section 4), and blocks for the same hook run in source order.
- `on every_model` runs once per distinct model load. Swarm caches loads, so loading the same model the same way twice runs the block once.
- `on model` only patches the **base** model's trackers. If the refiner reuses the base model, Swarm reloads it from its cache **without** your patch. Use `on every_model` (with `$load.type`) to patch that load too.
- If a Swarm step stops the build early (eg "just load model"), later hooks don't run.

### 8.3 Slot behavior

- `@image`, `@latent` and `@media` are three views of Swarm's single "current media" tracker:
  - Reading `@image` while it's a latent decodes it with the current VAE. Reading `@latent` from an image encodes it. Each conversion is added once and reused.
  - Writing `@image` or `@latent` sets the current media and its type. Video stays video.
  - `@media` is never converted, which is useful for video and audio.
- `@init_image` and `@mask` are read-only, and `null` when not present. Any slot that isn't set at that point reads as `null`.
- Writing a slot checks the Comfy type: `@model` needs a `MODEL` output, `@positive` a `CONDITIONING`, and so on.
- `reroute` also moves Swarm's trackers that point at the rerouted output, so later steps follow it.

## 9. Statements in detail

### 9.1 Changing inputs: `Node.input = value` and `set`

```
SwarmKSampler.sigma_max = 14.6
dec.vae = loader.VAE                             # connect an input to an output
SwarmKSampler.model_negative = null              # remove an input
VAEDecodeTiled?.tile_size = 768                  # optional: no error if there's no match
set SwarmKSampler { sigma_max: 14.6, rho: 7 }    # several inputs at once
```

- The node is a selector or a name. With several matches, **every** match changes.
- No match is an error unless the selector is optional (`?`).
- `null` removes the input, so it falls back to its default (or becomes disconnected).
- A float given to an integer input is rounded, with a warning.
- Values are checked against the input: dropdown values must be valid choices (with suggestions), and links must have a compatible type.

### 9.2 `reroute`

```
reroute dec -> tiled
```

Every input that links to output `old` is changed to link to output `new`, **except** inputs on `new` itself and on nodes upstream of `new`, which would create a loop. That exception is what makes "build `new` from `old`, then reroute" work. Swarm's trackers follow too (section 8.3). If nothing used `old`, you get a warning.

### 9.3 `splice`

```
# After an output: everything that used it now gets the chain's result
splice VAEDecode[last].IMAGE:
    sharp = ImageSharpen { image: $in, sharpen_radius: 1, sigma: 0.5, alpha: 0.3 }
    ImageScaleBy { image: $prev, upscale_method: "lanczos", scale_by: 1.5 }

# Before one input: only that input gets the chain's result
splice SwarmKSampler[first].model:
    PerturbedAttentionGuidance { model: $in, scale: 3 }
```

- **Direction:** a node on its own (`splice VAEDecode:`, meaning its first output) or one of its outputs goes **after**: everything that used that output gets the chain's result. One of its inputs goes **before**: only that input gets the result. You can write `splice after X:` or `splice before X.input:` to be explicit, and must when a name is both an input and an output of the node.
- Each line is a node literal, optionally named.
- `$in` is the original value: the output (after) or the input's current value (before). `$prev` is the previous line's result; on the first line it's the same as `$in`.
- The **last** line's output is the result.
- With several matches, the chain is built once per match.

### 9.4 `remove` and `bypass`

```
remove PreviewImage?             # delete; error if something still uses it
bypass ImageSharpen              # delete, wiring its users to its matching input
bypass SomeNode.image            # choose the input to pass through
```

- `remove` fails if a remaining node still links to a removed one, or (before `on final`) if Swarm still tracks it as current data.
- `bypass` connects each used output to the first connected input of the same type, or to the given input. If none fits, it's an error.

### 9.5 `save`

```
save @image
save big as "upscaled"
```

Adds an extra output through Swarm's own save node, so it shows up in the UI and history like any other image. Latents are decoded with the current VAE. The label is shown on the save node in the editor's workflow view (eg `save "upscaled"`) and written to the server log; it doesn't change the image, its file name or its metadata.

### 9.6 `if` / `elif` / `else`

```
if $model.compat ~ "flux":
    SwarmKSampler.cfg = 1
elif $model.compat == "stable-diffusion-xl-v1":
    on model:
        @model = FreeU_V2 { model: @model, b1: 1.3, b2: 1.4, s1: 0.9, s2: 0.2 }
else:
    log "no tweaks for " + $model.compat
```

- Everything is truthy except `false`, `null`, `0`, `""`, empty lists and selectors with no match.
- `if` can contain `on` blocks (top level only), and `on` blocks can contain `if`. An `if` inside a hook runs when that hook runs, so it can test the graph, eg `exists(...)`.

### 9.7 `for`

```
for dec in VAEDecode:
    splice dec:
        ImageSharpen { image: $in, sharpen_radius: 1, sigma: 0.5, alpha: 0.2 }
```

Runs the block once per matching node, in node order (section 11.3). The matches are collected before the first pass, so nodes created inside the loop aren't visited.

### 9.8 `require`, `log`, `fail`

```
require node "Image Blend (WAS)", "ColorMatch"
require model("4x-UltraSharp", folder: "upscale_models")
log "steps are " + $steps
log SwarmKSampler
log *
fail "This patch needs a refiner model"
```

- `require` stops with a clear message if a node class is missing or an expression is falsy. At top level it's checked before anything else runs.
- `log` writes to the server log and the editor's message panel. Nodes are written as their workflow JSON, and `log *` writes the whole workflow; in the editor, embedded image data is shortened to a placeholder.
- `fail` stops the generation with that message.

## 10. Expressions and functions

- **Arithmetic:** `+ - * / // %`. Integers stay integers unless a float or `/` is involved. `//` is floor division.
- **Strings:** `+` concatenates when either side is a string.
- **Comparison:** `== != < <= > >=`. `a ~ b` is a case-insensitive "contains"; `a ~= "regex"` is a regex match.
- **Logic:** `and`, `or`, `not`, with `( ... )` for grouping.
- **Precedence**, highest first: unary `-` and `not`, then `* / // %`, then `+ -`, then comparisons, then `and`, then `or`.

| Function | Result |
|---|---|
| `min(a, b, ...)`, `max(...)`, `abs(x)` | Numbers |
| `round(x)`, `round(x, digits)`, `floor(x)`, `ceil(x)` | Rounded number (integer without `digits`) |
| `int(x)`, `float(x)`, `str(x)`, `lower(s)`, `upper(s)` | Conversions |
| `exists(sel)`, `count(sel)` | Whether / how many nodes match (never errors) |
| `has_node("Class")` | Whether a node class is installed |
| `model(...)`, `has_model(...)` | Find a model file (section 12) |

## 11. Selectors

A selector finds **existing** nodes.

### 11.1 Class patterns

```
VAEDecode                    # exact class
"Image Blend (WAS)"          # quoted class name
VAEDecode|VAEDecodeTiled     # either class
"*Sampler*"                  # glob (globs must be quoted)
*                            # every node
id(9)                        # exact node ID (escape hatch)
```

A quoted string counts as a class pattern when followed by `{ . ( [ ? |`, or where nodes are expected (`set`, `remove`, `for ... in`, `exists(...)`, ...). Anywhere else it's a plain string.

### 11.2 Filters

```
CLIPTextEncode(text ~ "cat")             # input value test
SwarmKSampler(steps > 10 and cfg < 3)
VAEDecode(from SwarmKSampler[last])      # takes an input from that node
LoraLoader(to SwarmKSampler)             # feeds that node
SwarmKSampler(has model_negative)        # input is present
SwarmKSampler(new)                       # created by this patch
SwarmKSampler(not new)                   # created by Swarm
```

`X(a)(b)` and `X(a, b)` both mean "a and b". Inside a filter, a bare input name is that input's value. If the input holds a link, comparing it to a value is false.

### 11.3 Index and node order

`Sel[first]`, `Sel[last]`, `Sel[0]` and `Sel[-1]` pick one match. Node order is the order Swarm built the graph: its fixed IDs (below 100), then its dynamic IDs, then nodes your patch created. So `SwarmKSampler[first]` is normally the base sampler.

### 11.4 How many matches

- **Any number** is fine for input changes (`Sel.input = value`, `set`), `remove`, `bypass`, `for`, `splice`, `count` and `exists`.
- **Exactly one** is needed for `name = Sel` (otherwise the name holds them all, section 7.4), outputs, `reroute`, slots and node-literal fields. More than one is an error that suggests `[first]` or `[last]`.

### 11.5 Optional `?`

A `?` right after the selector (`VAEDecodeTiled?`, `SwarmKSampler[1]?`, no space) turns "no match" into a no-op, or `null` where one node is expected.

## 12. Model lookup

Model inputs (`ckpt_name`, `lora_name`, `model_name`, ...) are dropdowns that only accept ComfyUI's exact relative paths, such as `upscale\4x-UltraSharp.pth`. `model(...)` turns a loose name into that exact entry.

```
model("4x-UltraSharp")                      # uses the dropdown of the input it's assigned to
model("*UltraSharp*")                       # glob
model("upscale/4x-UltraSharp.pth")          # exact path (either slash)
model("detail", folder: "loras")            # a model folder, needed outside an input
model("detail", any: true)                  # pick the best of several matches
has_model("4x-UltraSharp", folder: "upscale_models")
```

**Where it looks:**

- As the value of a node input (in a node literal or `set`), it searches **that input's dropdown**. This works for any custom node with a model dropdown.
- Otherwise, or if that fails and `folder:` is given, it searches that model folder (`checkpoints`, `loras`, `vae`, `upscale_models`, `controlnet`, `clip`, ...). The folder listing is read fresh, so it also finds models added after ComfyUI started.

**Matching**, where the first rule that finds anything wins:

1. Exact path.
2. Exact path without extension.
3. Exact file name, with or without extension.
4. Glob match, if the query has `*` or `?`.
5. File name contains the query.
6. Path contains the query.

Matching ignores case and slash direction. A single match is used. Several matches is an error listing them, unless you pass `any: true`, which picks the shortest path. No match is an error that suggests close names. `has_model` returns `false` instead of failing.

## 13. Errors and validation

- **Parse errors** stop the generation before anything runs: `FlyPatch line 12, col 9: expected ':' after 'on model'`.
- **Runtime errors** stop it with the line number and source line in the message.
- **Warnings** (float rounded to an integer, reroute with no users, list that looks like a link) go to the log and the editor and never stop a generation.
- After `on raw`, if the patch changed anything, the graph is checked:
  - links on nodes the patch created or changed point at real outputs,
  - nothing links to a node the patch removed,
  - those nodes have all their required inputs,
  - there are no loops.

  Errors name the patch line responsible.
- **No node info:** with no local ComfyUI backend running, FlyPatch can't check class, input or output names. Outputs then need indexes (`.0`), and `model()` needs `folder:`.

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

**Latent upscale and a second sampler pass ("hires fix")**
```
on post_sample:
    big = LatentUpscaleBy { samples: @latent, upscale_method: "bislerp", scale_by: 1.5 }
    @latent = SwarmKSampler {
        model: @model, positive: @positive, negative: @negative, latent_image: big,
        noise_seed: $seed + 1, steps: $steps, cfg: $cfg,
        sampler_name: "euler", scheduler: "normal",
        start_at_step: $steps // 2, end_at_step: 10000,
        add_noise: "enable", return_with_leftover_noise: "disable",
    }
```

**Model upscale, then downscale (the "supersample" trick), keeping the original as an extra output**
```
on final_image:
    save @image as "before upscale"
    up = UpscaleModelLoader { model_name: model("4x-UltraSharp") }
    big = ImageUpscaleWithModel { upscale_model: up, image: @image }
    @image = ImageScaleBy { image: big, upscale_method: "lanczos", scale_by: 0.5 }
```

**A custom node with a quoted name, guarded by `require`**
```
require node "Image Film Grain"
on final_image:
    @image = "Image Film Grain" { image: @image, density: 0.6, intensity: 0.4, highlights: 1.0, supersample_factor: 4 }
```

**Tiled VAE decode everywhere**
```
for dec in VAEDecode:
    tiled = VAEDecodeTiled { samples: dec.samples, vae: dec.vae, tile_size: 768, overlap: 64 }
    reroute dec -> tiled
```

**Sampler internals Swarm doesn't expose**
```
set SwarmKSampler(not new) { sigma_max: 14.6, sigma_min: 0.03, rho: 7 }
```

**Debugging**
```
on raw:
    log SwarmKSampler
    log "nodes: " + count(*)
```

## 15. Swarm integration

- **Parameter:** `FlyPatch Script` lives in the advanced, toggleable `FlyPatch` group. It's saved in presets and image metadata like any other parameter. It needs the `comfy_dynamic_custom_workflows` permission (power users by default), because a patch can add any node.
- **Scope:** only workflows built by Swarm's workflow generator. Custom workflows run from the Comfy Workflow tab aren't patched.
- **Saved scripts:** stored as `Data/FlyPatch/<name>.flyp` (subfolders allowed) and shared by everyone with the permission.
- **Editor:** the parameter has syntax highlighting, a dropdown that loads saved scripts, and an **Edit** button that opens the full editor:
  - a code area with line numbers, indentation help and autocomplete (Ctrl+Space), with a description of the highlighted suggestion (statements, hooks and their slots, built-ins, functions, node signatures, input types/defaults/choices),
  - load / save / save-as / delete for saved scripts (Ctrl+S saves),
  - a live view of the workflow for the current Generate-tab parameters, patched or (with **Patched** unticked) as Swarm built it (Ctrl+Enter refreshes). While you type, it keeps showing the last working version until the script works again. In it:
    - new, changed and removed nodes are colored, and nodes show your script's names for them (and `save` labels). A node whose input *values* the patch set is **changed**; one where only connections moved (eg the node after a `splice`, or the users of a `reroute` or `bypass`) is **rewired**, in a quieter grey,
    - the wrench on a node that a hook's writable slot points at (eg the model after its LoRAs at `on model`, the decoded image at `on image`) offers a ready `on hook:` block for it. When several hooks point the same slot at the same output, only the earliest is offered (patching there does practically the same); `on model` is preferred over the base model's `every_model`,
    - hovering a node lights up its links, colored by data type,
    - the nodes the cursor's line affects are highlighted,
    - wrench buttons insert patch lines, copy buttons copy a node's script reference, and **+ Add node** inserts a new-node template.

### Implementation notes

Each hook is a workflow-generator step at a fixed priority. These must be rechecked if Swarm's step priorities change (`WorkflowGeneratorSteps.cs`):

| Hook | Mechanism | Priority |
|---|---|---|
| (plan pass) | `AddStep` | `-16` |
| `on model` | `AddStep` | `-14.5` (after model load `-15`) |
| `on every_model` | `AddModelGenStep` | `-2.5` (after Swarm's model-gen steps); uses `g.LoadingModel/LoadingClip/LoadingVAE` |
| `on pre_sample` | `AddStep` | `-5.5` (before the sampler `-5`) |
| `on post_sample` | `AddStep` | `-4.9` (before the refiner `-4`) |
| `on pre_decode` | `AddStep` | `0.5` (before decode `1`) |
| `on image` | `AddStep` | `1.5` (before segment processing `5`) |
| `on final_image` | `AddStep` | `99` (before the final save `100`) |
| `on final` | `AddStep` | `150` (before post-cleanup `200`) |
| `on raw` | `AddStep` | `10000` |

Slots map to `g.CurrentModel/CurrentTextEnc/CurrentVae`, `g.FinalPrompt/FinalNegativePrompt`, `g.CurrentMedia` (with `AsLatentImage`/`AsRawImage`), `g.BasicInputImage` and `g.FinalMask`.

### Open questions

1. **Patch library:** a `use "name"` statement to include saved patches.
2. **Per-section patches:** hooks for Swarm's `<segment>`/`<region>` prompt sections, or is `for` over samplers enough?
3. **Parameter overrides:** let a patch set Swarm parameters (`$steps = 30`) before generation.
4. **Bypass:** API-format workflows have no "bypass mode", so `bypass` rewires links. Is that enough?
