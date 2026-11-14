# FlyPatch

A [SwarmUI](https://github.com/mcmonkeyprojects/SwarmUI) extension that patches the ComfyUI workflow Swarm generates, using a small script language.

<!-- TODO: a short pitch and a screenshot of the editor. -->

## What it does

- Adds a **FlyPatch** parameter group to the Generate tab. Pick a saved script, or write one in the editor.
- Scripts add, change, splice, reroute, bypass or remove nodes at fixed points of the generation (after model load, before sampling, before decode, on the final image, ...).
- The editor shows a live preview of Swarm's workflow with the patch applied, highlights what each line touches, and can turn a workflow you changed in ComfyUI into a patch.

See [FlyPatch_Language.md](FlyPatch_Language.md) for the full language.

<!-- TODO: a small before/after example. -->

## Requirements and limits

- A ComfyUI backend (the self-start backend, or a ComfyUI API backend).
- Only workflows built by Swarm's workflow generator are patched, not custom workflows run from the Comfy Workflow tab.
- The editor's live preview needs a running local ComfyUI backend.
- Using scripts and saving them needs the `ComfyUI Dynamic Custom Workflows` permission. The editor's preview, Diff workflow, To ComfyUI and node autocomplete also need `ComfyUI Direct Calls`, like Swarm's own Comfy Workflow tab. Both go to power users and admins by default.

## Installation

1. Clone this repository into `SwarmUI/src/Extensions/` (so the files end up in `SwarmUI/src/Extensions/SwarmUI-FlyPatch/`).
2. Restart SwarmUI, using the update script or a `launch-dev` script so the extension gets built.

<!-- TODO: add the repository URL once published, and the Server -> Extensions route once listed. -->

## Usage

1. On the Generate tab, enable **Display Advanced Options**.
2. Open the **FlyPatch** group and turn it on.
3. Pick a saved script from the dropdown, or press **Edit Script** to write one.

Saved scripts can also run straight from the prompt, with Swarm's tag syntax: `<flypatch:sharpen>`, or `<flypatch[amount=0.8]:sharpen>` to change a setting. The scripts a prompt ran are kept in the image's parameters, so reusing them runs the same scripts on any server. See section 12 of the language reference.

<!-- TODO: walk through the editor (preview, wrench menu, Add node, Diff workflow, To ComfyUI). -->

## Saved scripts

- Your scripts are saved in `Data/FlyPatch/Users/<your user>/`.
- Scripts placed directly in `Data/FlyPatch/` (outside the `Users` folder) are shared: every user can load them. Saving one under the same name makes your own copy.
- The script text itself goes into the generation parameters, so presets and image metadata carry the whole script.

## Network connections

FlyPatch makes no external web connections.

## Updating and uninstalling

- Update from **Server -> Extensions**, or with `git pull` in the extension folder, then restart SwarmUI.
- To uninstall, delete the `SwarmUI-FlyPatch` folder and restart SwarmUI. Saved scripts stay in `Data/FlyPatch/`.

## Development

- `run_tests.bat` / `run_tests.sh` run the tests in `Tests/` (needs SwarmUI built once).
- `Tests/uitest/index.html` is a test page for the editor without a running Swarm (see the comment at its top).

## License

[MIT](LICENSE). Made by Berni.

<!-- TODO: where to report problems. -->
