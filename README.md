# FlyPatch

A [SwarmUI](https://github.com/mcmonkeyprojects/SwarmUI) extension that makes it easy to add new or modified nodes to any existing SwarmUI generation flow.

![The FlyPatch editor: a short patch on the left, Swarm's workflow with the patch applied on the right](docs/image/Screenshot_Editor.png)

Swarm builds a ComfyUI workflow for every generation. FlyPatch lets you change that workflow on the fly: put a node after the decode, swap a sampler setting Swarm doesn't expose, bypass a LoRA, and keep using Swarm's normal Generate tab for everything else.

No need to wait for someone to make yet another extension for the hot new custom nodes that just came out. Add support for them yourself, then share it with others by copy-pasting a few lines of text.

## What you can do

- **Add nodes** anywhere in the workflow, eg sharpen, upscale or color-correct the final image, or patch the model before sampling.
- **Change any node's values**, including the ones Swarm has no parameter for.
- **Bypass or remove** nodes Swarm adds.
- **See every change live.** The editor shows Swarm's real workflow for your current settings, with new, changed, rewired and removed nodes marked.
- **Click instead of type.** The wrench on any node, input or output offers ready-made patch lines, **+ Add node** searches every installed node, and **+ Add hook** inserts an `on` block for any build stage. A purple hook next to the wrench marks what a stage's slot holds.
- **Turn a ComfyUI edit into a patch.** Send Swarm's workflow to the Comfy Workflow tab, change it there, and **Diff workflow** writes the patch for you.
- **Reuse anywhere.** The whole patch is stored in the generation's parameters, so presets and image metadata carry it to any server.

A patch is a few readable lines:

```
splice after VAEDecode.IMAGE:
    new ImageSharpen { image: $in, sharpen_radius: 1, sigma: 0.5, alpha: 0.3 }

SwarmKSampler.steps = 8
SwarmKSampler.sampler_name = "dpmpp_2m_sde"

bypass LoraLoader
```

See the [full language reference](docs/FlyPatch_Language.md) for everything a script can do.

## Why a script language?

**"Why does it invent its own language?"**

It was first meant to be a graphical UI, but it quickly became clear that a UI flexible enough would get very complicated and end up recreating large parts of ComfyUI. It would need a save file format anyway. So why not make the saved steps readable by people? That's what a programming language is for.

**"But I don't want to learn this weird language!"**

Perfectly fair, neither do I. That's why the editor is full of small helper buttons that insert code snippets for you. The editor writes most of the code, and you just edit the snippets to do what you want.

**"Why not just use Python, C# or some other existing language?"**

A full language is very hard to sandbox safely, as it can do anything on your computer. And while it would look more familiar, you'd still have to learn its functions for changing workflows, so it would turn into a zoo of unfamiliar function calls. If you know Python, you'll pick up this syntax quickly.

**"But I can't code at all!"**

No problem, you can still use **Diff workflow**: change the workflow in the Comfy Workflow tab, and the editor turns whatever you changed into a FlyPatch script for you. Or have an AI assistant write the script, see [Writing scripts with an AI](#writing-scripts-with-an-ai).

## Requirements

- A ComfyUI backend that Swarm starts itself (Self-Start) or connects to (API). Installing node packs with a button needs Self-Start.
- On servers with several users: the *ComfyUI Dynamic Custom Workflows* permission to use scripts, and *ComfyUI Direct Calls* for the editor's preview. Power users have both by default.
- Some scripts might require custom node packs to be installed.

## Installation

1. Clone this repository into `SwarmUI/src/Extensions/`.
2. Restart SwarmUI with the update script or a `launch-dev` script, so the extension gets built.

## Usage

1. On the Generate tab, enable **Display Advanced Options**, then open the **FlyPatch** group and switch it on.
2. Pick a script from the dropdown, or press **Edit Script** to open the editor. FlyPatch comes with ready-to-use scripts under `builtin/`, and small examples of the language under `examples/`: sampler tweaks, FreeU and PAG, model upscaling, sharpening, tiled VAE decode, a hires pass, and more.
3. In the editor, write or click together your patch and check the preview. **Save** it to reuse it later, then press **Apply & Close**.
4. Generate as usual.

Scripts can declare settings (`param strength = 0.4 between 0 and 1`). Each one becomes a slider, checkbox, dropdown or text box in the FlyPatch group, so a saved script can be tuned without opening the editor.

To combine scripts, press **+ Add script** under the last one. They run from top to bottom, each working on what the ones above it did, each with its own settings.

### From the prompt

Saved scripts also run straight from the prompt, with Swarm's tag syntax:

- `<flypatch:sharpen>` runs the saved script `sharpen` on this generation.
- `<flypatch[strength=0.8, upscale=true]:sharpen>` also changes some of its settings.

The scripts a prompt ran are kept in the image's parameters too, so reusing them runs the same scripts on any server.

## Screenshots

**Scripting demo:** setting sampler values from the wrench menu, adding a node with **+ Add node**, then splicing in an upscale and using the script from the Generate tab.

https://github.com/user-attachments/assets/779bf612-ff92-4ce2-bf94-720b890a042e

**The FlyPatch group** on the Generate tab: the chosen script with its description, and its settings as normal Swarm controls.

<img src="docs/image/Screenshot_GenerateGroup.png" alt="The FlyPatch group on the Generate tab, with the Latent Upscale LBH script and its settings" width="446">

**Patch snippets:** the wrench on a node offers ready-made lines, like patching a slot in a build stage, inserting a node after it, setting its values, or bypassing it.

![The wrench menu for a text-encode node, listing patch snippets](docs/image/Screenshot_Snippets.png)

**Diff workflow:** send Swarm's workflow to ComfyUI, change it there, then import it back. FlyPatch compares the two and writes the patch, which you can use as the whole script or insert at the cursor.

<img src="docs/image/Screenshot_Diff.png" alt="The Diff workflow dialog, with its three steps: send to ComfyUI, change it there, import it back" width="736">

**Diff workflow demo:** adding a Scale Image to Total Pixels node in ComfyUI, then turning that change into a patch.

https://github.com/user-attachments/assets/a69b0a86-36dc-47d4-998b-000d26128586

## Saved scripts

- Your scripts are saved in `Data/FlyPatch/Users/<your user>/`.
- Scripts placed directly in `Data/FlyPatch/` (outside the `Users` folder) are shared: every user can load them. Saving one under the same name makes your own copy.
- The scripts that come with FlyPatch live in its `builtin/` (ready to use) and `examples/` (teaching the language) folders and can't be changed from the editor. Saving one makes your own copy, which is used instead from then on.

## Built-in scripts

FlyPatch comes with ready-to-use scripts, listed under `builtin/` in the script dropdown. Updating FlyPatch updates them and adds new ones.

Have a useful script of your own? Share it with a pull request. It should be generally useful to others, not just for one specific setup, clear how to use, and compatible with other scripts.

1. Put it in a fitting folder under `builtin/`, eg `builtin/upscale/`.
2. Follow the rules in [builtin/README.md](builtin/README.md), and test it in SwarmUI, also together with other scripts.
3. Open a pull request.

## Check before you download

Scripts can suggest custom nodes and models to download, including scripts that came with an image or preset. Make sure they're legit first: there are malicious node packs out there, and a node pack can run any code on your machine.

## Good to know

- FlyPatch patches the workflows Swarm builds from the Generate tab. Custom workflows run from the Comfy Workflow tab are left as they are.
- Patches are checked before anything generates. Errors name the line, and the editor highlights it.
- A script can name the node pack its custom nodes come from (`require node "X" from "https://github.com/owner/repo"`). If they're missing, FlyPatch links to it. Trusted packs ([TrustedNodePacks.cs](TrustedNodePacks.cs)) also get an **Install** button, which uses Swarm's own node installer.
- A script can also say which models it needs and where to get them (`model(["name_bf16", "name*"], folder: "loras", from: "https://...")`). Missing ones are listed before you generate, with the link. Some also get a **Download** button.
- A script set to **None** does nothing (it stays in the group until you remove it). With no script left, the FlyPatch group does nothing, also while it's switched on.
- Over page reloads, the browser remembers the FlyPatch values together in its local storage, for as long as Swarm's *Parameter Memory Duration* setting says. Swarm's usual per-value cookies can't hold long scripts. Generation, image metadata, presets and reuse work as for any other parameter.
- The script that runs is the copy kept in the parameters. The dropdown shows where it stands: just the name when it matches the saved script, an **Edited: name** entry at the top when it differs (picking the plain name below goes back to the saved version), **(not saved here)** when it came with a preset or image whose script this server doesn't have, and **Custom script (not saved)** for one without a name.

## Learn more

The [FlyPatch language reference](docs/FlyPatch_Language.md) covers everything a script can do: selectors, build stages (hooks), slots, settings, model lookup and recipes.

### Writing scripts with an AI

An AI assistant can write a script for you. Copy this prompt, fill in the parts in brackets, and send it:

```
Write a FlyPatch script for SwarmUI. First read the guide for writing them, and follow it:
https://github.com/Berni-k/SwarmUI-FlyPatch/blob/main/docs/Writing_Scripts_With_AI.md

What the script should do: [eg sharpen the final image a little, with a setting for how strong]
Node pack to use (if any): [eg https://github.com/owner/repo]
Models I use it with: [eg Flux, MiniMax H3, any]
```

Paste the script it writes into the editor (**Edit Script**) and check the preview. If it shows an error, send the error back to the AI.

## Updating and uninstalling

- Update, disable or uninstall it in **Server -> Extensions**, then restart SwarmUI. Updating with `git pull` in the extension folder works too.
- Saved scripts stay in `Data/FlyPatch/` when you uninstall.

## Changelog

### v1.2 (2026-11-29)

- **+ Add hook** in the editor inserts an `on` block for any build stage, and a purple hook in the workflow preview marks what a stage's slot holds.
- Ready-to-use MiniMax H3 RefMod scripts: apply a RefMod, or create one from a folder or from prompt images and videos.
- Script settings can offer the choices of a node input's dropdown, eg the installed models (`param x = "" in Node.input`).
- New selector filter `X(in @model)`: the nodes in a value's chain, eg the current model's loader.
- **Install** is only offered for node packs FlyPatch vouches for. Other packs, and models Swarm can't download, get **Manual Download** with step-by-step instructions.
- Safer scripts: time, size and depth limits, they stop when the generation is interrupted, and `model()` only finds models the user's role allows.
- A cleaner look that follows the theme, a clearer workflow preview, and a guide for writing scripts with an AI.
- **Changed:** writing a slot (`@image = ...`, or `splice after @image:`) is now the only way a script changes what Swarm builds on. `reroute` and `splice` on an output a slot holds are an error in build stages, and Swarm's own nodes can only be removed or bypassed in `on raw`.
- **Changed:** `splice after @slot:` leaves nodes already using the old value as they were, so an `every_model` splice no longer patches a shared model twice.
- Fixed removing or bypassing a node mid-build leaving Swarm's later steps a missing one, and a name after `from` or `to` in a filter being read as an input.

### v1.1 (2026-11-24)

- Several scripts at once with **+ Add script**, each with its own settings.
- Ready-to-use scripts: MiniMax H3 upscales and Lakonik's pi-H3 DWD, and NVIDIA RTX super resolution, HDR and frame generation. Plus ten examples of the language.
- **Install** and **Download** buttons for the node packs and models a script needs.
- Settings are kept in their own parameter, so presets and image metadata carry them.
- New in the language: `@audio`, `@sampled`, `branch`, `require model_class`, and ComfyUI's newer input types.
- **Changed:** `@model` written in `on pre_sample` is now for the main sampler only. To patch the model for everything, use `on model`.
- Fixed long scripts coming back outdated after a page reload, and the FlyPatch group turning itself on.

### v1.0 (2026-11-14)

First release.

## Problems and ideas

Please open an [issue on GitHub](https://github.com/Berni-k/SwarmUI-FlyPatch/issues).

## How it was made

FlyPatch was coded with the help of Claude Opus and manually reviewed. The C# server side and the language were looked over, while the JavaScript got only a lighter look (limited web development experience).

## License

[MIT](LICENSE). Made by Berni.
