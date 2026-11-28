/** Builds FlyPatch code snippets for actions on workflow nodes, inputs and outputs (used by the wrench menus and the node picker). */
class FlyPatchSnippets {
    /**
     * @param editor The FlyPatchEditor (for its workflow view, node info and script variables).
     */
    constructor(editor) {
        /** The editor. */
        this.editor = editor;
        /** Example pass-through nodes per data type (written after 'new'), used to pre-fill 'splice' blocks. '$in' is the original value. */
        this.spliceExamples = {
            IMAGE: 'ImageSharpen { image: $in, sharpen_radius: 1, sigma: 0.5, alpha: 0.3 }',
            LATENT: 'LatentUpscaleBy { samples: $in, upscale_method: "bislerp", scale_by: 1.5 }',
            MODEL: 'FreeU_V2 { model: $in, b1: 1.3, b2: 1.4, s1: 0.9, s2: 0.2 }',
            CONDITIONING: 'ConditioningSetTimestepRange { conditioning: $in, start: 0, end: 1 }',
            MASK: 'GrowMask { mask: $in, expand: 4, tapered_corners: true }'
        };
    }

    /** The workflow view. */
    get view() {
        return this.editor.view;
    }

    /** Node class info, or an empty map. */
    get classes() {
        return this.editor.nodeClasses || {};
    }

    /** Writes a JSON value as a FlyPatch literal. */
    literal(value) {
        if (value == null) {
            return 'null';
        }
        return JSON.stringify(value);
    }

    /** A variable name based on some text (snake_case, eg CLIPTextEncode becomes clip_text_encode), made unique against the script's existing names. */
    uniqueName(base) {
        let spaced = `${base}`.replace(/([a-z0-9])([A-Z])/g, '$1 $2').replace(/([A-Z])([A-Z][a-z])/g, '$1 $2');
        let words = spaced.split(/[^A-Za-z0-9]+/).filter(w => w.length > 0);
        let name = words.map(w => w.toLowerCase()).join('_') || 'node';
        if (/^\d/.test(name)) {
            name = `n${name}`;
        }
        if (name.length > 24) {
            name = name.substring(0, 24);
        }
        let taken = new Set(this.editor.autocomplete.scriptVariables().concat(flyPatchSyntax.statementKeywords, flyPatchSyntax.wordKeywords, flyPatchSyntax.constants));
        let result = name;
        for (let i = 2; taken.has(result); i++) {
            result = `${name}${i}`;
        }
        return result;
    }

    /** A 'splice' block body line for a data type: a fitting node to start from, otherwise '$in' (a pass-through line to replace). */
    spliceBody(type) {
        let example = this.spliceExamples[type];
        if (example && (!this.editor.nodeClasses || this.classes[example.split(' ')[0]])) {
            return `\tnew ${example}`;
        }
        return `\t$in`;
    }

    /** Comfy data type of each slot. */
    get slotTypes() {
        return { model: 'MODEL', clip: 'CLIP', vae: 'VAE', positive: 'CONDITIONING', negative: 'CONDITIONING', latent: 'LATENT', image: 'IMAGE' };
    }

    /**
     * A snippet that patches a slot in a hook, eg 'on model:' with '@model = new FreeU_V2 { model: @model, ... }'.
     * Uses a fitting node for the slot's type when there is one, otherwise a pass-through '@slot = @slot' to replace.
     * For 'every_model' the line is wrapped in an 'if $load.type == ...' check for the load it was recorded in.
     */
    hookSnippet(marker) {
        let line = this.slotPatchLine(marker.slot);
        if (marker.hook == 'every_model' && marker.load) {
            return `on every_model:\n\tif $load.type == ${this.literal(marker.load)}:\n\t\t${line}`;
        }
        return `on ${marker.hook}:\n\t${line}`;
    }

    /** A line that writes a slot (without '@'): through a fitting node for the slot's type when there is one, otherwise a pass-through '@slot = @slot' to replace. */
    slotPatchLine(slotName) {
        let slot = `@${slotName}`;
        let example = this.spliceExamples[this.slotTypes[slotName]];
        if (example && (!this.editor.nodeClasses || this.classes[example.split(' ')[0]])) {
            return `${slot} = new ${example.replaceAll('$in', slot)}`;
        }
        return `${slot} = ${slot}`;
    }

    /** The slot each hook's example block writes ('raw' has none). */
    get hookExampleSlots() {
        return { model: 'model', every_model: 'model', pre_sample: 'model', post_sample: 'latent', pre_decode: 'latent', image: 'image', final_image: 'image' };
    }

    /** An example block for a hook, not tied to any node: writes the hook's main slot, eg 'on image:' with '@image = new ImageSharpen { ... }'. */
    hookBlockSnippet(hook) {
        let slot = this.hookExampleSlots[hook];
        if (!slot) {
            return `on ${hook}:\n\tremove PreviewImage?  # the finished workflow: any node can be changed or removed here`;
        }
        if (hook == 'every_model') {
            return `on every_model:\n\tif $load.type == "Base":\n\t\t${this.slotPatchLine(slot)}`;
        }
        return `on ${hook}:\n\t${this.slotPatchLine(slot)}`;
    }

    /** The '+ Add hook' menu: one example block per hook, in the order they run, with the slots each can read and write. */
    hookMenu() {
        let items = [];
        for (let hook of flyPatchSyntax.hooks) {
            items.push({ label: `on ${hook}: ${flyPatchSyntax.hookDocs[hook]}`, detail: flyPatchSyntax.hookSlotDocs[hook], code: this.hookBlockSnippet(hook), kind: 'hook' });
        }
        return { title: 'Add a hook block (in the order they run)', items: items };
    }

    /** The hook icon's menu for a node or one of its outputs: just its hook actions. */
    hookMenuFor(target) {
        let graph = this.view.graph;
        if (!graph || !graph.workflow[target.id]) {
            return { title: 'Node not found', items: [] };
        }
        let node = graph.workflow[target.id];
        let where = target.kind == 'output' ? ` . ${this.view.outputName(node.class_type, target.index)}` : '';
        return { title: `Hooks on ${node.class_type} #${target.id}${where}`, items: this.hookActions(target.id, target.kind == 'output' ? target.index : null) };
    }

    /** Menu items for patching a node through the hooks whose slots point at it (optionally only those for one output). */
    hookActions(id, outputIndex = null) {
        let items = [];
        for (let marker of this.view.markersFor(id)) {
            if (outputIndex != null && marker.output != outputIndex) {
                continue;
            }
            let where = marker.load ? `"on ${marker.hook}" (${marker.load})` : `"on ${marker.hook}"`;
            items.push({ label: `Patch @${marker.slot} in ${where}`, code: this.hookSnippet(marker), kind: 'hook' });
        }
        return items;
    }

    /** Writes 'set target { ... }' on one line, or on several if it would be long. */
    setBlock(target, entries) {
        let oneLine = `set ${target} { ${entries.join(', ')} }`;
        if (oneLine.length <= 90) {
            return oneLine;
        }
        return `set ${target} {\n${entries.map(e => `\t${e},`).join('\n')}\n}`;
    }

    /** Menu order of snippet categories: hook blocks, adding nodes, changing nodes, removing nodes, then helpers without a category (naming, logging). */
    get kindOrder() {
        return ['hook', 'add', 'change', 'remove'];
    }

    /** Builds the menu for a wrench target. Returns {title, items: [{label, code, kind?}]}, grouped by category. */
    actionsFor(target) {
        let graph = this.view.graph;
        if (!graph || !graph.workflow[target.id]) {
            return { title: 'Node not found', items: [] };
        }
        let menu;
        if (target.kind == 'input') {
            menu = this.inputActions(target.id, target.input);
        }
        else if (target.kind == 'output') {
            menu = this.outputActions(target.id, target.index);
        }
        else {
            menu = this.nodeActions(target.id);
        }
        let rank = item => {
            let index = this.kindOrder.indexOf(item.kind);
            return index < 0 ? this.kindOrder.length : index;
        };
        menu.items = menu.items.map((item, i) => ({ item: item, i: i })).sort((a, b) => rank(a.item) - rank(b.item) || a.i - b.i).map(x => x.item);
        return menu;
    }

    /** Actions for a whole node. */
    nodeActions(id) {
        let view = this.view;
        let workflow = view.graph.workflow;
        let node = workflow[id];
        let sel = view.selectorFor(id);
        let inputs = node.inputs || {};
        let widgets = Object.keys(inputs).filter(n => !view.isLink(inputs[n], workflow));
        let items = this.hookActions(id);
        items.push({ label: 'Give it a name (to use it later)', code: `${this.uniqueName(node.class_type)} = ${sel}` });
        if (widgets.length > 0) {
            items.push({ label: 'Set its values', code: this.setBlock(sel, widgets.map(n => `${flyPatchSyntax.nameText(n)}: ${this.literal(inputs[n])}`)), kind: 'change' });
        }
        if (view.outputType(id, 0) != null || (view.graph.consumers[id] || []).length > 0) {
            items.push({ label: 'Insert a node after it (first output)', code: `splice after ${sel}:\n${this.spliceBody(view.outputType(id, 0))}`, kind: 'add' });
        }
        // At the top level (run on the finished workflow): in build stages, only nodes the script made with 'new' can be taken out.
        items.push({ label: 'Bypass it (connect its users to its input)', code: `bypass ${sel}`, kind: 'remove', topLevel: true });
        items.push({ label: 'Remove it', code: `remove ${sel}`, kind: 'remove', topLevel: true });
        items.push({ label: 'Log it (its JSON goes to the messages)', code: `log ${sel}` });
        return { title: `${node.class_type} #${id}`, items: items };
    }

    /** Actions for one input of a node. */
    inputActions(id, input) {
        let view = this.view;
        let workflow = view.graph.workflow;
        let node = workflow[id];
        let sel = view.selectorFor(id);
        let target = `${sel}.${flyPatchSyntax.nameText(input)}`;
        let inputs = node.inputs || {};
        let isSet = input in inputs;
        // An input the workflow leaves out (shown with its default) starts from that default.
        let unset = isSet ? null : view.unsetWidgets(node.class_type, inputs).find(u => u.name == input);
        let value = unset ? unset.value : inputs[input];
        let items = [];
        if (view.isLink(value, workflow)) {
            let src = `${value[0]}`;
            let srcRef = `${view.selectorFor(src)}.${view.outputMember(src, value[1])}`;
            let type = view.linkType(src, value[1], id, input);
            items.push({ label: `Insert a node before '${input}'`, code: `splice before ${target}:\n${this.spliceBody(type)}`, kind: 'add' });
            items.push({ label: `Connect '${input}' to another output`, code: `${target} = ${srcRef}  # change to the new source`, kind: 'change' });
            items.push({ label: `Disconnect '${input}'`, code: `${target} = null`, kind: 'remove' });
        }
        else {
            items.push({ label: `Set '${input}'`, code: `${target} = ${this.literal(value)}`, kind: 'change' });
            let info = this.classes[node.class_type];
            let def = info ? info.i.find(i => i[0] == input) : null;
            if (def && def[3] && def[3].length > 1) {
                let others = def[3].filter(o => o != value).slice(0, 3).map(o => this.literal(o)).join(', ');
                items.push({ label: `Set '${input}' to another choice`, code: `${target} = ${this.literal(def[3].find(o => o != value))}  # also: ${others}`, kind: 'change' });
            }
            if (isSet) {
                items.push({ label: `Remove '${input}' (use its default)`, code: `${target} = null`, kind: 'remove' });
            }
        }
        return { title: `${node.class_type} #${id} . ${input}`, items: items };
    }

    /** Actions for one output of a node. */
    outputActions(id, index) {
        let view = this.view;
        let node = view.graph.workflow[id];
        let ref = `${view.selectorFor(id)}.${view.outputMember(id, index)}`;
        let type = view.outputType(id, index);
        let items = this.hookActions(id, index);
        items.push({ label: 'Insert a node after this output', code: `splice after ${ref}:\n${this.spliceBody(type)}`, kind: 'add' });
        items.push({ label: 'Give it a name (to use it later)', code: `${this.uniqueName(view.outputName(node.class_type, index))} = ${ref}` });
        if (type == 'IMAGE' || type == 'LATENT') {
            items.push({ label: 'Save it as an extra output', code: `save ${ref} as "${node.class_type} ${view.outputName(node.class_type, index)}"`, kind: 'add' });
        }
        items.push({ label: 'Move everything that uses it to another output', code: `reroute ${ref} -> ${ref}  # change the right side to the new output`, kind: 'change' });
        return { title: `${node.class_type} #${id} . ${view.outputName(node.class_type, index)}${type ? ` (${type})` : ''}`, items: items };
    }

    /** A snippet that creates a new node of the given class, with its required inputs filled in (links as 'null' placeholders, widgets with their defaults). */
    newNodeSnippet(className) {
        let info = this.classes[className];
        let name = this.uniqueName(className);
        let classText = flyPatchSyntax.nameText(className);
        if (!info) {
            return `${name} = new ${classText} { }`;
        }
        let lines = [];
        let optional = [];
        for (let input of info.i) {
            if (!input[2]) {
                optional.push(`${input[0]} (${input[1]})`);
                continue;
            }
            let isWidget = ['INT', 'FLOAT', 'STRING', 'BOOLEAN', 'COMBO'].includes(input[1]);
            if (isWidget) {
                let value = input.length > 4 ? input[4] : (input[3] ? input[3][0] : null);
                lines.push(`\t${flyPatchSyntax.nameText(input[0])}: ${this.literal(value)},`);
            }
            else {
                lines.push(`\t${flyPatchSyntax.nameText(input[0])}: null,  # connect: ${input[1]}`);
            }
        }
        // Optional inputs are listed in a comment at the end of the first line, so every line of the snippet is code.
        let optionalNote = optional.length > 0 ? `  # optional: ${optional.join(', ')}` : '';
        if (lines.length == 0) {
            return `${name} = new ${classText} { }${optionalNote}`;
        }
        return `${name} = new ${classText} {${optionalNote}\n${lines.join('\n')}\n}`;
    }
}

/** A small floating menu of snippet actions, each showing a highlighted preview of the code it inserts. */
class FlyPatchMenu extends FlyPatchPopup {
    /**
     * @param host Element to put the menu in.
     */
    constructor(host) {
        super(createDiv(null, 'flypatch-panel flypatch-scroll flypatch-menu'), host);
        /** Called with the chosen item's code, and the item itself. */
        this.onPick = null;
        /** Current items. */
        this.items = [];
        this.elem.addEventListener('click', e => {
            let elem = e.target.closest('.flypatch-menu-item');
            if (elem && this.onPick) {
                let item = this.items[parseInt(elem.dataset.index)];
                this.close();
                this.onPick(item.code, item);
            }
        });
        /** Element the menu was last shown next to (so its button can toggle it). */
        this.anchor = null;
        this.closeOnOutsideClick('.flypatch-wf-wrench, .flypatch-wf-hookbtn, .flypatch-add-hook-button');
    }

    /**
     * Shows the menu next to an anchor element.
     * @param anchor Element to place the menu next to.
     * @param menu {title, items: [{label, code, detail?, kind?, topLevel?}]} from FlyPatchSnippets.
     * @param onPick Called with the chosen code, and the chosen item.
     */
    show(anchor, menu, onPick) {
        this.anchor = anchor;
        this.items = menu.items;
        this.onPick = onPick;
        let html = `<div class="flypatch-muted flypatch-bar">${escapeHtmlNoBr(menu.title)}</div>`;
        if (menu.items.length == 0) {
            html += `<div class="flypatch-empty">No actions.</div>`;
        }
        // Each entry's edge shows its category: hook blocks, adding nodes, changing them, removing them (helpers like naming have none).
        let tones = { hook: 'flypatch-tone-hook', add: 'flypatch-tone-ok', change: 'flypatch-tone-warn', remove: 'flypatch-tone-error' };
        for (let i = 0; i < menu.items.length; i++) {
            let item = menu.items[i];
            let tone = tones[item.kind] ? ` ${tones[item.kind]}` : '';
            let detailHtml = item.detail ? `<div class="flypatch-muted flypatch-lines">${escapeHtmlNoBr(item.detail)}</div>` : '';
            html += `<div class="flypatch-menu-item flypatch-box flypatch-edge flypatch-stack${tone}" data-index="${i}"><div>${escapeHtmlNoBr(item.label)}</div>${detailHtml}<pre class="flypatch-code flypatch-lines">${flyPatchSyntax.toHtml(item.code)}</pre></div>`;
        }
        this.elem.innerHTML = html;
        this.elem.style.display = 'block';
        FlyPatchPopup.placeNear(this.elem, anchor);
    }
}

/** A searchable node class picker: type to filter, arrows + enter (or click) to insert a new-node snippet. Shows a preview of the snippet for the highlighted node. */
class FlyPatchNodePicker extends FlyPatchPopup {
    /**
     * @param host Element to put the picker in.
     * @param snippets The FlyPatchSnippets builder.
     */
    constructor(host, snippets) {
        super(createDiv(null, 'flypatch-panel flypatch-stack flypatch-picker'), host);
        /** Snippet builder. */
        this.snippets = snippets;
        this.elem.innerHTML = `<input type="text" class="auto-input-text flypatch-picker-search" placeholder="Search nodes by name or category..." autocomplete="off"><div class="flypatch-picker-body"><div class="flypatch-grow flypatch-scroll flypatch-picker-results"></div><pre class="flypatch-code flypatch-grow flypatch-picker-preview"></pre></div>`;
        this.search = this.elem.querySelector('.flypatch-picker-search');
        this.resultsElem = this.elem.querySelector('.flypatch-picker-results');
        this.preview = this.elem.querySelector('.flypatch-picker-preview');
        /** Current matching class names. */
        this.results = [];
        /** Called with the chosen snippet. */
        this.onPick = null;
        /** Max results listed. */
        this.maxResults = 80;
        this.search.addEventListener('input', () => this.update());
        this.search.addEventListener('keydown', e => this.onKey(e));
        this.resultsElem.addEventListener('mousemove', e => {
            let item = e.target.closest('.flypatch-picker-item');
            if (item && parseInt(item.dataset.index) != this.selected) {
                this.selected = parseInt(item.dataset.index);
                this.renderSelection();
            }
        });
        this.resultsElem.addEventListener('click', e => {
            let item = e.target.closest('.flypatch-picker-item');
            if (item) {
                this.selected = parseInt(item.dataset.index);
                this.pick();
            }
        });
        this.closeOnOutsideClick('.flypatch-add-node-button');
    }

    /** Opens the picker next to an anchor element. */
    show(anchor, onPick) {
        this.onPick = onPick;
        this.elem.style.display = 'block';
        this.search.value = '';
        this.update();
        FlyPatchPopup.placeNear(this.elem, anchor, true);
        this.search.focus();
    }

    /** Re-filters the results for the search text. */
    update() {
        let classes = this.snippets.classes;
        let query = this.search.value.trim().toLowerCase();
        let starts = [];
        let contains = [];
        let category = [];
        for (let name of Object.keys(classes)) {
            let lower = name.toLowerCase();
            if (query.length == 0 || lower.startsWith(query)) {
                starts.push(name);
            }
            else if (lower.includes(query)) {
                contains.push(name);
            }
            else if ((classes[name].c || '').toLowerCase().includes(query)) {
                category.push(name);
            }
        }
        this.results = starts.concat(contains, category).slice(0, this.maxResults);
        this.selected = 0;
        let html = '';
        if (Object.keys(classes).length == 0) {
            html = this.snippets.editor.nodeInfoPending ? `<div class="flypatch-empty">Loading node info...</div>` : `<div class="flypatch-empty">No node info available yet (is a ComfyUI backend running? It may still be starting - try again in a moment)</div>`;
        }
        for (let i = 0; i < this.results.length; i++) {
            let name = this.results[i];
            html += `<div class="flypatch-row flypatch-list-item flypatch-picker-item" data-index="${i}"><span class="flypatch-ellipsis">${escapeHtmlNoBr(name)}</span><span class="flypatch-muted flypatch-ellipsis">${escapeHtmlNoBr(classes[name].c || '')}</span></div>`;
        }
        this.resultsElem.innerHTML = html;
        this.renderSelection();
    }

    /** Highlights the selected result and shows its snippet preview. */
    renderSelection() {
        for (let item of this.resultsElem.querySelectorAll('.flypatch-picker-item')) {
            item.classList.toggle('flypatch-selected', parseInt(item.dataset.index) == this.selected);
        }
        let selectedElem = this.resultsElem.querySelector('.flypatch-selected');
        if (selectedElem) {
            selectedElem.scrollIntoView({ block: 'nearest' });
        }
        let name = this.results[this.selected];
        this.preview.innerHTML = name ? flyPatchSyntax.toHtml(this.snippets.newNodeSnippet(name)) : '';
    }

    /** Keyboard navigation in the search box (Escape is handled by FlyPatchPopup). */
    onKey(e) {
        if (this.moveSelection(e, this.results.length)) {
            this.renderSelection();
        }
        else if (e.key == 'Enter') {
            e.preventDefault();
            this.pick();
        }
    }

    /** Inserts the highlighted node's snippet. */
    pick() {
        let name = this.results[this.selected];
        if (!name) {
            return;
        }
        this.close();
        if (this.onPick) {
            this.onPick(this.snippets.newNodeSnippet(name));
        }
    }
}
