# Writing FlyPatch scripts with an AI

This file is for an AI assistant asked to write a FlyPatch script for someone.

All files named here are in the FlyPatch repository on GitHub, [github.com/Berni-k/SwarmUI-FlyPatch](https://github.com/Berni-k/SwarmUI-FlyPatch). If you have a copy of it on disk (eg in `SwarmUI/src/Extensions/SwarmUI-FlyPatch/`), read them there. Otherwise open the links. If a GitHub page doesn't load for you, the same file is available as plain text at `https://raw.githubusercontent.com/Berni-k/SwarmUI-FlyPatch/main/<path>`, eg [the language reference](https://raw.githubusercontent.com/Berni-k/SwarmUI-FlyPatch/main/docs/FlyPatch_Language.md).

## What FlyPatch is

FlyPatch is a [SwarmUI](https://github.com/mcmonkeyprojects/SwarmUI) extension. For every generation from the Generate tab, Swarm builds a ComfyUI workflow. A FlyPatch script (a *patch*, saved as a `.flyp` text file) changes that workflow while it's built: it adds nodes, sets inputs Swarm has no parameter for, or bypasses nodes. Everything else about the generation stays Swarm's.

A script is written in FlyPatch's own small language. It looks a bit like Python (indented blocks, `#` comments) but isn't: there's no `def` or `import`, and `true`, `false`, `null` are lowercase. It's not a ComfyUI workflow JSON, not Python code and not a Swarm extension. Don't write any of those.

## Read these first

- **[The language reference](https://github.com/Berni-k/SwarmUI-FlyPatch/blob/main/docs/FlyPatch_Language.md) (`docs/FlyPatch_Language.md`). Read all of it before writing anything.** It's the one document that explains the whole language, from the build stages (hooks) and slots to model lookup, recipes and how to write scripts that work together with others.
- [The rules for built-in scripts](https://github.com/Berni-k/SwarmUI-FlyPatch/blob/main/builtin/README.md) (`builtin/README.md`): what a good script includes. Follow them for every script, not only shared ones.
- Complete scripts to copy the style from: the [`builtin/`](https://github.com/Berni-k/SwarmUI-FlyPatch/tree/main/builtin) folder (ready-to-use scripts, eg [builtin/upscale/RTX Super Resolution.flyp](https://github.com/Berni-k/SwarmUI-FlyPatch/blob/main/builtin/upscale/RTX%20Super%20Resolution.flyp)) and the [`examples/`](https://github.com/Berni-k/SwarmUI-FlyPatch/tree/main/examples) folder (small ones that each teach one thing).
- The source of every node you use, for its exact class name, inputs, dropdown choices and outputs. A script names a node by its class name (its key in the pack's `NODE_CLASS_MAPPINGS`, or its `node_id` in newer packs), not by the display name. Inputs come from `INPUT_TYPES` (or `define_schema`), outputs from `RETURN_TYPES` / `RETURN_NAMES`.
  - ComfyUI's own nodes: `nodes.py` and `comfy_extras/` in [ComfyUI](https://github.com/Comfy-Org/ComfyUI).
  - Swarm's own nodes (`SwarmKSampler`, ...): [ExtraNodes](https://github.com/mcmonkeyprojects/SwarmUI/tree/master/src/BuiltinExtensions/ComfyUIBackend/ExtraNodes) in SwarmUI.
  - Custom nodes: the node pack's own repository, from the user or its `require node ... from` link.
  - Model family names for `require model_class` and `$model.compat` (eg `flux-1`, `minimax-h3`): [T2IModelClassSorter.cs](https://github.com/mcmonkeyprojects/SwarmUI/blob/master/src/Text2Image/T2IModelClassSorter.cs) in SwarmUI.

Never guess a class name, input or dropdown value. If you can't read the source, say so, and ask the user to look the node up in the FlyPatch editor (**+ Add node**, or the wrench on a node in the preview).

## Ask before you write

Make sure you know what the script should do before writing it. Ask the user when it isn't clear:

- **A large node pack.** Many custom node packs can do far more than one or two nodes that tweak something: whole samplers, loaders, upscalers, video tools, dozens of options. Don't try to cover all of it. Ask which feature the user actually wants, at which point (the model, the latents after sampling, the final image, ...), and which settings they want to tune. Then write a small script for that. If they want several separate things, write one script per job, since FlyPatch can run several scripts in a row.
- Which models it's for (all of them, or one family like Flux or MiniMax H3), and whether it's for images, videos or both.
- Whether a change to the model is for everything (base and refiner), or only for the main sampler.

## Good practice

- **Use what's already there.** If Swarm has a parameter for it (refiner, upscaling, LoRAs, ...), tell the user instead of writing a script. Prefer nodes that come with ComfyUI over custom nodes, and don't use an old node pack for something ComfyUI now does itself.
- **One job per script, a few readable lines.** Don't add options nobody asked for.
- **Start with a `#` line saying what the script does.** It's shown as the description in the FlyPatch group.
- **Declare what it needs at the top:** `require model_class` if it only works with some models, `require node ... from "https://github.com/owner/repo"` for every custom node, and `model([...], folder: ..., from: ...)` for every model it loads. Keep model lists short: the official files (check their real names, eg on Hugging Face), then a `*` fallback.
- **Use `param` for the values people will want to tune**, with a range or a list of choices and a short comment. Don't make every node input a setting.
- **Make it stack** (section 14 of the language reference): change things in the right `on` block through its slot and build on the slot's current value, replace something by writing the slot instead of removing nodes, and put a change only your script needs in a `branch`.
- **Find nodes by class, never by ID.** Add `?` when a node might not be there (`VAEDecodeTiled?.tile_size = 768`).
- **Only link node packs and models from their real sources.** A node pack can run any code on the user's machine, so don't suggest packs you can't name the real repository of.

## Checking and handing it over

- You usually can't run the script. Tell the user to paste it into the FlyPatch editor (**Edit Script** in the FlyPatch group on the Generate tab): the preview shows Swarm's workflow with the changes marked, and errors name the line. Fix what they send back.
- If it's meant to run together with other scripts, ask them to generate once with those too.
- Give the whole script in one code block, then say in a line or two what it does, what to install first, and where it goes in the script list if that matters.
- If you can write files and the user wants it saved: a `.flyp` file in `Data/FlyPatch/Users/<their user>/` (their own scripts) or `Data/FlyPatch/` (shared with every user), inside the SwarmUI folder. Only save where the user says.
