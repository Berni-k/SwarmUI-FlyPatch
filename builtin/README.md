# Built-in FlyPatch scripts

Ready-to-use scripts that come with FlyPatch. They show up in the FlyPatch script dropdown as `builtin/<folder>/<name>`, and run from the prompt too, eg `<flypatch:builtin/upscale/latent upscale>`.

They're read-only in the editor. Saving one makes your own copy, which is used instead from then on. Updating FlyPatch updates the built-in scripts, but not your copies.

(`examples/` next to this folder holds small scripts that teach the language. This folder is for scripts people use as they are.)

## Adding a script

1. Put it in a topic folder: `upscale/`, `sampling/`, or a model family like `minimax-h3/`. Use plain names with spaces, no dots: the path becomes the name people pick and type into prompt tags, so keep it stable once released.
2. Follow the rules below, and try it in SwarmUI.
3. Open a pull request. By contributing, the script falls under FlyPatch's MIT license.

## Rules

These make sure someone who just picks the script gets told what's missing, with a link or a button to fix it, before anything runs.

- **Make it useful to others.** It should solve something many people need, not just fit one specific setup.
- **Make it clear how to use.** Someone who just picks it should understand what it does and what each setting changes, without reading the code.
- **Start with a `#` comment line saying what the script does.** It's shown as the description in the FlyPatch group. More comment lines can follow, eg which models it was tested with.
- **Say which models it's for, if it only works with some:** `require model_class "minimax-h3"` (a model family like `flux-1`, or an exact architecture). People with another model selected get told before they generate.
- **Name the node pack of every custom node:** `require node "X", "Y" from "https://github.com/owner/repo"`. Missing nodes are then listed with a link to the pack. To give it an **Install** button, also add the pack to [TrustedNodePacks.cs](../TrustedNodePacks.cs). Nodes that come with ComfyUI itself need no line.
- **Say where to get every model:** `model(["name_bf16", "name*"], folder: "loras", from: "https://...")`.
  - Write the names as strings, not variables.
  - Give `folder:` (or use the call as a node input's value), so the model can be checked before running.
  - Link `from:` straight to the `.safetensors` or `.gguf` file (eg a Hugging Face `/resolve/` link) to get a **Download** button.
  - A list of names is tried in order: put the recommended file first and a `*` fallback last, so other versions of the same model work too.
- **Use `param` for anything people may want to tune**, with a range or choices, so it shows as a control in the FlyPatch group.
- **Make it stack** if it changes the model, the latents or the output: work through the build stage's slots (`@model`, `@latent`, `@audio`, `@image`) instead of looking up Swarm's nodes by class, and replace by writing the slot instead of removing nodes. A change only your script needs (eg a LoRA right after the loader for your own sampler) goes into a `branch`, not Swarm's chain. See [Writing scripts that stack](../docs/FlyPatch_Language.md#14-writing-scripts-that-stack).

See the [language reference](../docs/FlyPatch_Language.md) for everything a script can do.
