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

    /** An input name as written after '.', quoted if it isn't a plain identifier. */
    member(name) {
        return /^[A-Za-z_]\w*$/.test(name) ? name : `"${name}"`;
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
        let slot = `@${marker.slot}`;
        let example = this.spliceExamples[this.slotTypes[marker.slot]];
        let line = example && (!this.editor.nodeClasses || this.classes[example.split(' ')[0]]) ? `${slot} = new ${example.replaceAll('$in', slot)}` : `${slot} = ${slot}`;
        if (marker.hook == 'every_model' && marker.load) {
            return `on every_model:\n\tif $load.type == ${this.literal(marker.load)}:\n\t\t${line}`;
        }
        return `on ${marker.hook}:\n\t${line}`;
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
            items.push({ label: 'Set its values', code: this.setBlock(sel, widgets.map(n => `${this.member(n)}: ${this.literal(inputs[n])}`)), kind: 'change' });
        }
        if (view.outputType(id, 0) != null || (view.graph.consumers[id] || []).length > 0) {
            items.push({ label: 'Insert a node after it (first output)', code: `splice after ${sel}:\n${this.spliceBody(view.outputType(id, 0))}`, kind: 'add' });
        }
        items.push({ label: 'Bypass it (connect its users to its input)', code: `bypass ${sel}`, kind: 'remove' });
        items.push({ label: 'Remove it', code: `remove ${sel}`, kind: 'remove' });
        items.push({ label: 'Log it (its JSON goes to the messages)', code: `log ${sel}` });
        return { title: `${node.class_type} #${id}`, items: items };
    }

    /** Actions for one input of a node. */
    inputActions(id, input) {
        let view = this.view;
        let workflow = view.graph.workflow;
        let node = workflow[id];
        let sel = view.selectorFor(id);
        let target = `${sel}.${this.member(input)}`;
        let value = (node.inputs || {})[input];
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
            items.push({ label: `Remove '${input}' (use its default)`, code: `${target} = null`, kind: 'remove' });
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
        let classText = this.view.classText(className);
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
                lines.push(`\t${this.member(input[0])}: ${this.literal(value)},`);
            }
            else {
                lines.push(`\t${this.member(input[0])}: null,  # connect: ${input[1]}`);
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
class FlyPatchMenu {
    /**
     * @param host Element to put the menu in (inside the modal, so Bootstrap's focus trap doesn't fight it).
     */
    constructor(host) {
        /** The menu element. */
        this.elem = createDiv(null, 'flypatch-menu');
        this.elem.style.display = 'none';
        host.appendChild(this.elem);
        /** Called with the chosen item's code. */
        this.onPick = null;
        /** Current items. */
        this.items = [];
        this.elem.addEventListener('click', e => {
            let item = e.target.closest('.flypatch-menu-item');
            if (item && this.onPick) {
                let code = this.items[parseInt(item.dataset.index)].code;
                this.close();
                this.onPick(code);
            }
        });
        document.addEventListener('mousedown', e => {
            if (this.isOpen() && !this.elem.contains(e.target) && !e.target.closest('.flypatch-wf-wrench')) {
                this.close();
            }
        });
        document.addEventListener('keydown', e => {
            if (e.key == 'Escape' && this.isOpen()) {
                e.stopPropagation();
                this.close();
            }
        }, true);
    }

    /** True if showing. */
    isOpen() {
        return this.elem.style.display != 'none';
    }

    /** Hides the menu. */
    close() {
        this.elem.style.display = 'none';
    }

    /**
     * Shows the menu next to an anchor element.
     * @param anchor Element to place the menu next to.
     * @param menu {title, items: [{label, code}]} from FlyPatchSnippets.
     * @param onPick Called with the chosen code.
     */
    show(anchor, menu, onPick) {
        this.items = menu.items;
        this.onPick = onPick;
        let html = `<div class="flypatch-menu-title">${escapeHtmlNoBr(menu.title)}</div>`;
        if (menu.items.length == 0) {
            html += `<div class="flypatch-menu-empty">No actions.</div>`;
        }
        for (let i = 0; i < menu.items.length; i++) {
            let item = menu.items[i];
            let kindClass = item.kind ? ` fp-kind-${item.kind}` : '';
            html += `<div class="flypatch-menu-item${kindClass}" data-index="${i}"><div class="flypatch-menu-label">${escapeHtmlNoBr(item.label)}</div><pre class="flypatch-menu-code">${flyPatchSyntax.toHtml(item.code)}</pre></div>`;
        }
        this.elem.innerHTML = html;
        this.elem.style.display = 'block';
        FlyPatchMenu.placeNear(this.elem, anchor);
    }

    /** Places a fixed-position popup below (or above, if there's no room) an anchor element, kept inside the window. */
    static placeNear(elem, anchor, preferAbove = false) {
        let rect = anchor.getBoundingClientRect();
        let width = elem.offsetWidth;
        let height = elem.offsetHeight;
        let left = Math.min(rect.right - width, window.innerWidth - width - 8);
        left = Math.max(8, left);
        let below = rect.bottom + 4;
        let above = rect.top - height - 4;
        let top = preferAbove ? (above >= 8 ? above : below) : (below + height <= window.innerHeight - 8 ? below : above);
        top = Math.max(8, Math.min(top, window.innerHeight - height - 8));
        elem.style.left = `${left}px`;
        elem.style.top = `${top}px`;
    }
}

/** A searchable node class picker: type to filter, arrows + enter (or click) to insert a new-node snippet. Shows a preview of the snippet for the highlighted node. */
class FlyPatchNodePicker {
    /**
     * @param host Element to put the picker in.
     * @param snippets The FlyPatchSnippets builder.
     */
    constructor(host, snippets) {
        /** Snippet builder. */
        this.snippets = snippets;
        /** The picker element. */
        this.elem = createDiv(null, 'flypatch-picker');
        this.elem.style.display = 'none';
        this.elem.innerHTML = `<input type="text" class="auto-input-text flypatch-picker-search" placeholder="Search nodes by name or category..." autocomplete="off"><div class="flypatch-picker-body"><div class="flypatch-picker-results"></div><pre class="flypatch-picker-preview"></pre></div>`;
        host.appendChild(this.elem);
        this.search = this.elem.querySelector('.flypatch-picker-search');
        this.resultsElem = this.elem.querySelector('.flypatch-picker-results');
        this.preview = this.elem.querySelector('.flypatch-picker-preview');
        /** Current matching class names. */
        this.results = [];
        /** Highlighted index. */
        this.selected = 0;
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
        document.addEventListener('mousedown', e => {
            if (this.isOpen() && !this.elem.contains(e.target) && !e.target.closest('.flypatch-add-node-button')) {
                this.close();
            }
        });
    }

    /** True if showing. */
    isOpen() {
        return this.elem.style.display != 'none';
    }

    /** Hides the picker. */
    close() {
        this.elem.style.display = 'none';
    }

    /** Opens the picker next to an anchor element. */
    show(anchor, onPick) {
        this.onPick = onPick;
        this.elem.style.display = 'block';
        this.search.value = '';
        this.update();
        FlyPatchMenu.placeNear(this.elem, anchor, true);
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
            html = this.snippets.editor.nodeInfoPending ? `<div class="flypatch-menu-empty">Loading node info...</div>` : `<div class="flypatch-menu-empty">No node info available yet (is a ComfyUI backend running? It may still be starting - try again in a moment)</div>`;
        }
        for (let i = 0; i < this.results.length; i++) {
            let name = this.results[i];
            html += `<div class="flypatch-picker-item" data-index="${i}"><span class="flypatch-picker-name">${escapeHtmlNoBr(name)}</span><span class="flypatch-picker-cat">${escapeHtmlNoBr(classes[name].c || '')}</span></div>`;
        }
        this.resultsElem.innerHTML = html;
        this.renderSelection();
    }

    /** Highlights the selected result and shows its snippet preview. */
    renderSelection() {
        for (let item of this.resultsElem.querySelectorAll('.flypatch-picker-item')) {
            item.classList.toggle('flypatch-picker-selected', parseInt(item.dataset.index) == this.selected);
        }
        let selectedElem = this.resultsElem.querySelector('.flypatch-picker-selected');
        if (selectedElem) {
            selectedElem.scrollIntoView({ block: 'nearest' });
        }
        let name = this.results[this.selected];
        this.preview.innerHTML = name ? flyPatchSyntax.toHtml(this.snippets.newNodeSnippet(name)) : '';
    }

    /** Keyboard navigation in the search box. */
    onKey(e) {
        if (e.key == 'ArrowDown' || e.key == 'ArrowUp') {
            e.preventDefault();
            let count = this.results.length;
            if (count > 0) {
                this.selected = (this.selected + (e.key == 'ArrowDown' ? 1 : count - 1)) % count;
                this.renderSelection();
            }
        }
        else if (e.key == 'Enter') {
            e.preventDefault();
            this.pick();
        }
        else if (e.key == 'Escape') {
            e.preventDefault();
            e.stopPropagation();
            this.close();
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
