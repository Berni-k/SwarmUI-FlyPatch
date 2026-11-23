# Built-in FlyPatch scripts

Ready-to-use scripts that come with FlyPatch. They show up in the FlyPatch script dropdown as `builtin/<folder>/<name>`, and run from the prompt too, eg `<flypatch:builtin/upscale/latent upscale>`.

They're read-only in the editor. Saving one makes your own copy, which is used instead from then on. Updating FlyPatch updates the built-in scripts, but not your copies.

(`examples/` next to this folder holds small scripts that teach the language. This folder is for scripts people use as they are.)

## Adding a script

1. Put it in a topic folder: `upscale/`, `sampling/`, or a model family like `minimax-h3/`. Use plain names with spaces, no dots: the path becomes the name people pick and type into prompt tags, so keep it stable once released.
2. Follow the rules below.
3. Run FlyPatch's tests (`run_tests.bat` or `run_tests.sh` in the FlyPatch folder; they need SwarmUI built once). A script that breaks a rule fails with what to change.
4. Open a pull request. By contributing, the script falls under FlyPatch's MIT license.

## Rules

These make sure someone who just picks the script gets told what's missing, with a link or a button to fix it, before anything runs.

- **Start with a `#` comment line saying what the script does.** It's shown as the description in the FlyPatch group. More comment lines can follow, eg which models it was tested with.
- **Name the node pack of every custom node:** `require node "X", "Y" from "https://github.com/owner/repo"`. Missing nodes then get an **Install** button and install-by-hand steps. Nodes that come with ComfyUI itself need no line. If the tests don't know one of those, add it to `Tests/core_nodes.txt` (only nodes a plain ComfyUI install has).
- **Say where to get every model:** `model(["name_bf16", "name*"], folder: "loras", from: "https://...")`.
  - Write the names as strings, not variables.
  - Give `folder:` (or use the call as a node input's value), so the model can be checked before running.
  - Link `from:` straight to the `.safetensors` or `.gguf` file (eg a Hugging Face `/resolve/` link) to get a **Download** button.
  - A list of names is tried in order: put the recommended file first and a `*` fallback last, so other versions of the same model work too.
- **Use `param` for anything people may want to tune**, with a range or choices, so it shows as a control in the FlyPatch group.

See the [language reference](../docs/FlyPatch_Language.md) for everything a script can do.
