/** Link colors per Comfy data type (ComfyUI's default dark palette). '*' is the fallback. */
flyPatchTypeColors = {
    'CLIP': '#FFD500',
    'CLIP_VISION': '#A8DADC',
    'CLIP_VISION_OUTPUT': '#AD7452',
    'CONDITIONING': '#FFA931',
    'CONTROL_NET': '#6EE7B7',
    'IMAGE': '#64B5F6',
    'LATENT': '#FF9CF9',
    'MASK': '#81C784',
    'MODEL': '#B39DDB',
    'STYLE_MODEL': '#C2FFAE',
    'VAE': '#FF6E6E',
    'NOISE': '#B0B0B0',
    'GUIDER': '#66FFFF',
    'SAMPLER': '#ECB4B4',
    'SIGMAS': '#CDFFCD',
    'TAESD': '#DCC274',
    '*': '#99AA99'
};

/** Read-only list view of a ComfyUI API-format workflow, ordered roughly by execution, with link arcs on hover and a patch diff overlay. */
class FlyPatchWorkflowView {
    /**
     * @param container Scrollable element to render into.
     * @param getClasses Function returning the node class info map (from FlyPatchNodeInfo), or null.
     */
    constructor(container, getClasses) {
        /** Scrollable container. */
        this.container = container;
        /** Returns the node class info map, or null. */
        this.getClasses = getClasses;
        /** The node list element (positioned, holds the arc overlay). */
        this.list = createDiv(null, 'flypatch-wf-list');
        container.appendChild(this.list);
        /** Width of the left gutter where link arcs are drawn. */
        this.gutter = 56;
        /** Nodes with more outgoing links than this don't get always-on (ghost) arcs for their outputs, to avoid clutter. */
        this.maxGhostOutputs = 1;
        /** How far (px) a link attaching to a collapsed header shifts up (inputs) or down (outputs) from its middle. */
        this.headerPortOffset = 4;
        /** Cached SVG markup of the ghost arcs, or null when the layout changed. */
        this.ghostCache = null;
        new ResizeObserver(() => {
            this.ghostCache = null;
            this.drawLinks();
        }).observe(this.list);
        /** Last preview response from the server. */
        this.data = null;
        /** 'patched' or 'original'. */
        this.mode = 'patched';
        /** Lowercase filter text. */
        this.filter = '';
        /** IDs of expanded nodes, per mode. */
        this.expanded = new Set();
        /** Graph built from the currently shown workflow. */
        this.graph = null;
        /** Node currently hovered. */
        this.hovered = null;
        this.list.addEventListener('mouseover', e => {
            let row = e.target.closest('.flypatch-wf-node');
            let id = row && !row.classList.contains('flypatch-state-removed') ? row.dataset.id : null;
            if (id != this.hovered) {
                this.hovered = id;
                this.drawLinks();
            }
        });
        this.list.addEventListener('mouseleave', () => {
            this.hovered = null;
            this.drawLinks();
        });
        this.list.addEventListener('click', e => this.onClick(e));
    }

    /** Sets the server preview response and re-renders. */
    setData(data) {
        this.data = data;
        this.render();
    }

    /** Switches between 'original' and 'patched'. */
    setMode(mode) {
        this.mode = mode;
        this.render();
    }

    /** Sets the filter text. */
    setFilter(text) {
        this.filter = text.trim().toLowerCase();
        this.applyFilter();
    }

    /** Returns true if a JSON value is a link [id, index] to a node in the workflow. */
    isLink(value, workflow) {
        return Array.isArray(value) && value.length == 2 && (typeof value[0] == 'string' || typeof value[0] == 'number') && Number.isInteger(value[1]) && workflow[`${value[0]}`] != null;
    }

    /** Sort key that mimics Swarm's node order: fixed IDs (< 100), then dynamic numeric IDs, then anything else. */
    orderKey(id) {
        let num = parseInt(id);
        if (`${num}` != id) {
            return [2, 0, id];
        }
        return [num < 100 ? 0 : 1, num, id];
    }

    /** Compares two node IDs by <see cref="orderKey"/>. */
    compareIds(a, b) {
        let ka = this.orderKey(a);
        let kb = this.orderKey(b);
        for (let i = 0; i < 3; i++) {
            if (ka[i] < kb[i]) {
                return -1;
            }
            if (ka[i] > kb[i]) {
                return 1;
            }
        }
        return 0;
    }

    /** Builds input/consumer link maps and a topological order for a workflow. */
    buildGraph(workflow) {
        let ids = Object.keys(workflow);
        let sources = {};
        let consumers = {};
        for (let id of ids) {
            sources[id] = [];
            consumers[id] = [];
        }
        for (let id of ids) {
            let inputs = workflow[id].inputs || {};
            for (let name of Object.keys(inputs)) {
                let value = inputs[name];
                if (this.isLink(value, workflow)) {
                    let src = `${value[0]}`;
                    sources[id].push({ input: name, src: src, index: value[1] });
                    consumers[src].push({ dst: id, input: name, index: value[1] });
                }
            }
        }
        let remaining = {};
        for (let id of ids) {
            remaining[id] = new Set(sources[id].map(s => s.src)).size;
        }
        let ready = ids.filter(id => remaining[id] == 0);
        let order = [];
        let done = new Set();
        while (ready.length > 0) {
            ready.sort((a, b) => this.compareIds(a, b));
            let id = ready.shift();
            order.push(id);
            done.add(id);
            let seen = new Set();
            for (let c of consumers[id]) {
                if (seen.has(c.dst)) {
                    continue;
                }
                seen.add(c.dst);
                remaining[c.dst]--;
                if (remaining[c.dst] == 0) {
                    ready.push(c.dst);
                }
            }
        }
        let leftovers = ids.filter(id => !done.has(id)).sort((a, b) => this.compareIds(a, b));
        order = order.concat(leftovers);
        return { workflow: workflow, sources: sources, consumers: consumers, order: order };
    }

    /** Name of a node's output, from node info if available. */
    outputName(classType, index) {
        let classes = this.getClasses() || {};
        let info = classes[classType];
        if (info && info.o[index]) {
            return info.o[index][0];
        }
        return `out${index}`;
    }

    /**
     * The widget inputs of a node class that the given inputs don't set (so ComfyUI uses their defaults), from node info: [{name, value}],
     * value being the default (or a dropdown's first choice). Inputs without a known default, and dynamic sub-inputs ('mode.x'), are left out.
     */
    unsetWidgets(classType, inputs) {
        let classes = this.getClasses() || {};
        let info = classes[classType];
        let result = [];
        if (!info) {
            return result;
        }
        for (let def of info.i) {
            let name = def[0];
            if (name in inputs || name.includes('.')) {
                continue;
            }
            if (def.length > 4) {
                result.push({ name: name, value: def[4] });
            }
            else if (def[3] && def[3].length > 0) {
                result.push({ name: name, value: def[3][0] });
            }
        }
        return result;
    }

    /** Short display text for a widget value. */
    formatValue(value, max) {
        let text = JSON.stringify(value);
        if (text == null) {
            text = `${value}`;
        }
        if (max && text.length > max) {
            text = text.substring(0, max - 1) + '…';
        }
        return text;
    }

    /** Builds the HTML for a link to another node. */
    linkHtml(workflow, id, suffix) {
        let node = workflow[id];
        let cls = node ? node.class_type : '?';
        return `<a class="flypatch-link flypatch-wf-link" data-target="${escapeHtmlNoBr(id)}">#${escapeHtmlNoBr(id)} ${escapeHtmlNoBr(cls)}${suffix ? '.' + escapeHtmlNoBr(suffix) : ''}</a>`;
    }

    /** Renders the whole list. */
    render() {
        let data = this.data;
        this.hovered = null;
        if (!data) {
            this.list.innerHTML = `<div class="flypatch-empty">No preview yet.</div>`;
            return;
        }
        if (data.no_backend) {
            this.graph = null;
            this.list.innerHTML = `<div class="flypatch-empty"><b>Waiting for ComfyUI</b><br>The preview needs a running ComfyUI backend, and none is running yet. Start one (Server tab, Backends), or wait while it starts: the preview shows up by itself.</div>`;
            return;
        }
        let patchedMode = this.mode == 'patched';
        let workflow = patchedMode ? data.patched : data.original;
        if (!workflow) {
            let reason = patchedMode ? (data.patch_error || 'No patched workflow.') : (data.original_error || 'No workflow.');
            this.list.innerHTML = `<div class="flypatch-empty">${escapeHtml(reason)}</div>`;
            this.graph = null;
            return;
        }
        let graph = this.buildGraph(workflow);
        this.graph = graph;
        let created = new Set(patchedMode ? (data.created || []) : []);
        let changed = patchedMode ? (data.changed || {}) : {};
        let rewired = patchedMode ? (data.rewired || {}) : {};
        let html = `<svg class="flypatch-wf-arcs" width="${this.gutter}"></svg>`;
        let index = 0;
        for (let id of graph.order) {
            index++;
            let state = created.has(id) ? 'created' : (changed[id] ? 'changed' : (rewired[id] ? 'rewired' : 'normal'));
            html += this.nodeHtml(graph, id, index, state, new Set(changed[id] || []), new Set(rewired[id] || []));
        }
        let removed = patchedMode ? Object.keys(data.removed || {}) : [];
        if (removed.length > 0) {
            html += `<div class="flypatch-muted flypatch-title flypatch-wf-section-title">Removed by the patch</div>`;
            for (let id of removed.sort((a, b) => this.compareIds(a, b))) {
                html += this.removedNodeHtml(id, data.removed[id]);
            }
        }
        this.list.innerHTML = html;
        this.list.style.paddingLeft = `${this.gutter}px`;
        this.applyFilter();
    }

    /** HTML for one node row. State is 'created', 'changed' (an input value changed), 'rewired' (only connections changed) or 'normal'. */
    nodeHtml(graph, id, index, state, changedInputs, rewiredInputs) {
        let node = graph.workflow[id];
        let inputs = node.inputs || {};
        let summary = [];
        for (let name of Object.keys(inputs)) {
            if (!this.isLink(inputs[name], graph.workflow) && summary.length < 4) {
                summary.push(`${name}=${this.formatValue(inputs[name], 28)}`);
            }
        }
        let badgeText = { created: 'new', changed: 'changed', rewired: 'rewired' }[state];
        // The node's edge and badge show what the patch did to it.
        let tone = { created: ' flypatch-tone-ok', changed: ' flypatch-tone-warn', rewired: ' flypatch-tone-soft' }[state] || '';
        let badge = badgeText ? `<span class="flypatch-badge${tone}">${badgeText}</span>` : '';
        let expanded = this.expanded.has(id);
        // The patch's names for this node, with the blocks they were given in (eg 'sharp =', 'for dec: tiled =', 'for dec'). Patched view only: node IDs can differ in the original workflow.
        let names = this.mode == 'patched' && this.data && this.data.node_names ? this.data.node_names[id] : null;
        let nameHtml = '';
        if (names && names.length > 0) {
            let labelHtml = n => {
                // Dim the block context ('on model: ', 'for dec: ', 'splice: ', 'branch: '); match only those, since save labels may contain ': ' themselves.
                let context = n.match(/^(?:(?:on \w+|for \w+|splice|branch): )*/)[0];
                return context.length == 0 ? escapeHtmlNoBr(n) : `<span class="flypatch-soft">${escapeHtmlNoBr(context)}</span>${escapeHtmlNoBr(n.substring(context.length))}`;
            };
            let shown = names.slice(0, 3).map(labelHtml).join('<span class="flypatch-soft"> · </span>');
            let more = names.length > 3 ? `<span class="flypatch-soft"> +${names.length - 3}</span>` : '';
            nameHtml = `<span class="flypatch-mono" title="${escapeHtmlNoBr('Names in the patch script:\n' + names.join('\n'))}">${shown}${more}</span>`;
        }
        let html = `<div class="flypatch-wf-node flypatch-box flypatch-edge flypatch-state-${state}${tone}${expanded ? ' flypatch-expanded' : ''}" data-id="${escapeHtmlNoBr(id)}">`;
        html += `<div class="flypatch-row flypatch-wf-head"><span class="flypatch-soft flypatch-wf-caret">${expanded ? '▾' : '▸'}</span><span class="flypatch-muted flypatch-wf-index"><span class="flypatch-wf-index-num">${index}</span>${this.copyHtml(this.nodeReference(id))}</span>${nameHtml}<span class="flypatch-title">${escapeHtmlNoBr(node.class_type)}</span><span class="flypatch-muted flypatch-mono">#${escapeHtmlNoBr(id)}</span>${badge}<span class="flypatch-muted flypatch-mono flypatch-ellipsis">${escapeHtmlNoBr(summary.join('  '))}</span>${this.toolsHtml('node', '', this.hookHtml(id, null))}</div>`;
        if (expanded) {
            html += this.bodyHtml(graph, id, changedInputs, rewiredInputs);
        }
        html += '</div>';
        return html;
    }

    /** HTML for an expanded node's inputs and outputs. */
    bodyHtml(graph, id, changedInputs, rewiredInputs) {
        let node = graph.workflow[id];
        let inputs = node.inputs || {};
        let base = this.nodeReference(id);
        let html = '<div class="flypatch-wf-body">';
        // Input lines the patch changed the value of, or only reconnected: tinted in the node's matching color.
        let changedClass = ' flypatch-tone-warn flypatch-tint';
        let rewiredClass = ' flypatch-tone-soft flypatch-tint';
        let names = Object.keys(inputs);
        let unset = this.unsetWidgets(node.class_type, inputs).filter(u => !changedInputs.has(u.name) && !rewiredInputs.has(u.name));
        if (names.length > 0 || unset.length > 0) {
            html += '<div class="flypatch-wf-subtitle flypatch-subtitle-in">Inputs</div>';
        }
        for (let name of names) {
            let value = inputs[name];
            let valueHtml;
            if (this.isLink(value, graph.workflow)) {
                let src = `${value[0]}`;
                valueHtml = `${this.typeDot(this.linkType(src, value[1], id, name))}← ${this.linkHtml(graph.workflow, src, this.outputName(graph.workflow[src].class_type, value[1]))}`;
            }
            else {
                valueHtml = escapeHtmlNoBr(this.formatValue(value, 0));
            }
            let rowTone = changedInputs.has(name) ? changedClass : (rewiredInputs.has(name) ? rewiredClass : '');
            html += `<div class="flypatch-row flypatch-wf-row${rowTone}" data-input="${escapeHtmlNoBr(name)}">${this.copyHtml(`${base}.${flyPatchSyntax.nameText(name)}`)}${this.portNameHtml(escapeHtmlNoBr(name))}<span class="flypatch-grow flypatch-mono flypatch-lines">${valueHtml}</span>${this.toolsHtml('input', `data-name="${escapeHtmlNoBr(name)}"`)}</div>`;
        }
        // Widgets the workflow leaves out, with their defaults (optional ones run with it; FlyPatch fills in required ones on nodes the script changes). The script can still set them.
        for (let u of unset) {
            html += `<div class="flypatch-row flypatch-wf-row flypatch-input-unset" data-input="${escapeHtmlNoBr(u.name)}" title="Not set in the workflow: this is its default">${this.copyHtml(`${base}.${flyPatchSyntax.nameText(u.name)}`)}${this.portNameHtml(escapeHtmlNoBr(u.name))}<span class="flypatch-grow flypatch-mono flypatch-lines">${escapeHtmlNoBr(this.formatValue(u.value, 0))} <i>(default)</i></span>${this.toolsHtml('input', `data-name="${escapeHtmlNoBr(u.name)}"`)}</div>`;
        }
        for (let [set, rowClass, text] of [[changedInputs, changedClass, 'removed'], [rewiredInputs, rewiredClass, 'disconnected']]) {
            for (let name of set) {
                if (!(name in inputs)) {
                    html += `<div class="flypatch-row flypatch-wf-row${rowClass}">${this.portNameHtml(escapeHtmlNoBr(name))}<span class="flypatch-grow flypatch-mono"><i>(${text})</i></span></div>`;
                }
            }
        }
        let byIndex = {};
        for (let c of graph.consumers[id]) {
            (byIndex[c.index] = byIndex[c.index] || []).push(c);
        }
        let classes = this.getClasses() || {};
        let info = classes[node.class_type];
        let outputCount = info ? info.o.length : Math.max(-1, ...Object.keys(byIndex).map(k => parseInt(k))) + 1;
        if (outputCount > 0) {
            html += '<div class="flypatch-wf-subtitle flypatch-subtitle-out">Outputs</div>';
        }
        for (let i = 0; i < outputCount; i++) {
            let users = byIndex[i] || [];
            let label = this.outputName(node.class_type, i) + (info ? ` (${info.o[i][1]})` : '');
            let usersHtml = users.length == 0 ? '<i>unused</i>' : users.map(u => `→ ${this.linkHtml(graph.workflow, u.dst, u.input)}`).join('<br>');
            let dot = this.typeDot(info ? info.o[i][1] : (users.length > 0 ? this.linkType(id, i, users[0].dst, users[0].input) : null));
            html += `<div class="flypatch-row flypatch-wf-row" data-output="${i}">${this.copyHtml(`${base}.${this.outputMember(id, i)}`)}${this.portNameHtml(`${dot}${escapeHtmlNoBr(label)}`)}<span class="flypatch-grow flypatch-mono flypatch-lines">${usersHtml}</span>${this.toolsHtml('output', `data-index="${i}"`, this.hookHtml(id, i))}</div>`;
        }
        html += '</div>';
        return html;
    }

    /** HTML for the name of an input or output in an expanded node (its HTML given), in the column before its value. */
    portNameHtml(nameHtml) {
        return `<span class="flypatch-muted flypatch-mono flypatch-wf-name">${nameHtml}</span>`;
    }

    /** HTML for a copy button that copies the given script reference (eg 'VAEDecode[last].samples') to the clipboard. */
    copyHtml(reference) {
        return `<button class="flypatch-icon-button flypatch-reveal flypatch-wf-copy" data-copy="${escapeHtmlNoBr(reference)}" title="Copy '${escapeHtmlNoBr(reference)}' for use in the script"><svg viewBox="0 0 24 24" width="13" height="13" aria-hidden="true"><path fill="currentColor" d="M16 1H4c-1.1 0-2 .9-2 2v14h2V3h12V1zm3 4H8c-1.1 0-2 .9-2 2v14c0 1.1.9 2 2 2h11c1.1 0 2-.9 2-2V7c0-1.1-.9-2-2-2zm0 16H8V7h11v14z"/></svg></button>`;
    }

    /** How the script should refer to a node: the patch's own top-level name for it if it has one (patched view), otherwise a selector. */
    nodeReference(id) {
        let names = this.mode == 'patched' && this.data && this.data.node_names ? this.data.node_names[id] : null;
        let topLevel = (names || []).find(n => !n.includes(': ') && n.endsWith(' ='));
        return topLevel ? topLevel.substring(0, topLevel.length - 2) : this.selectorFor(id);
    }

    /** Copies text to the clipboard. Falls back to a hidden textarea inside the view (outside the modal, Bootstrap's focus trap would break it) when the async clipboard isn't allowed (plain http over LAN). */
    copyToClipboard(text) {
        if (navigator.clipboard && window.isSecureContext) {
            navigator.clipboard.writeText(text);
            return;
        }
        let temp = document.createElement('textarea');
        temp.style.position = 'fixed';
        temp.style.opacity = '0';
        temp.style.left = '-9999px';
        temp.value = text;
        this.container.appendChild(temp);
        temp.focus();
        temp.select();
        document.execCommand('copy');
        temp.remove();
    }

    /**
     * HTML for the buttons at the end of a node's header or of an input or output line: the hook button (its HTML given, if any; see hookHtml)
     * and the wrench, which opens the patch-action menu for it.
     */
    toolsHtml(kind, attrs, hookHtml = '') {
        return `<span class="flypatch-wf-tools">${hookHtml}<button class="flypatch-icon-button flypatch-reveal flypatch-wf-wrench" data-kind="${kind}" ${attrs} title="Patch actions: insert a line into the script"><svg viewBox="0 0 24 24" width="13" height="13" aria-hidden="true"><path fill="currentColor" d="M22.7 19l-9.1-9.1c.9-2.3.4-5-1.5-6.9-2-2-5-2.4-7.4-1.3L9 6 6 9 1.6 4.7C.4 7.1.9 10.1 2.9 12.1c1.9 1.9 4.6 2.4 6.9 1.5l9.1 9.1c.4.4 1 .4 1.4 0l2.3-2.3c.5-.4.5-1.1.1-1.4z"/></svg></button></span>`;
    }

    /**
     * HTML for the purple hook button on a node (outputIndex null) or one of its outputs, when a hook slot points at it; otherwise ''.
     * It opens a menu of 'on hook' snippets that patch that slot.
     */
    hookHtml(id, outputIndex) {
        let markers = this.markersFor(id).filter(m => outputIndex == null || m.output == outputIndex);
        if (markers.length == 0) {
            return '';
        }
        let names = markers.map(m => `@${m.slot} in "on ${m.hook}"${m.load ? ` (${m.load})` : ''}`);
        let attrs = outputIndex == null ? 'data-kind="node"' : `data-kind="output" data-index="${outputIndex}"`;
        let title = escapeHtmlNoBr(`Hook slots holding this:\n${names.join('\n')}\nClick to insert an 'on' block that patches it`);
        return `<button class="flypatch-icon-button flypatch-tone-hook flypatch-wf-hookbtn" ${attrs} title="${title}"><svg viewBox="0 0 24 24" width="13" height="13" aria-hidden="true"><path fill="currentColor" d="M19 9c0-1.3-.84-2.4-2-2.82V2h-2v4.18C13.84 6.6 13 7.7 13 9s.84 2.4 2 2.82V15c0 2.21-1.79 4-4 4s-4-1.79-4-4v-1h3L5 9v6c0 3.31 2.69 6 6 6s6-2.69 6-6v-3.18c1.16-.41 2-1.51 2-2.82zm-3 1c-.55 0-1-.45-1-1s.45-1 1-1 1 .45 1 1-.45 1-1 1z"/></svg></button>`;
    }

    /** The hook markers for a node in the current view (which hook slots point at it): [{hook, slot, output, load?}]. Used for the wrench's 'on hook' snippets. */
    markersFor(id) {
        if (!this.data) {
            return [];
        }
        let markers = this.mode == 'patched' ? this.data.patched_markers : this.data.original_markers;
        return (markers && markers[id]) || [];
    }

    /**
     * A FlyPatch selector that finds the given node by class and position (which survives Swarm's dynamic node IDs).
     * Like the language, positions count Swarm's nodes in node order (fixed IDs, then dynamic IDs), including ones the patch removed (they keep their place)
     * and never patch-created ones. Patch-created nodes get '(new)' and a position among those. A bare class is used when it can only mean this node.
     */
    selectorFor(id) {
        let workflow = this.graph.workflow;
        let className = workflow[id].class_type;
        let patched = this.mode == 'patched' && this.data;
        let created = new Set(patched ? (this.data.created || []) : []);
        let removed = patched ? Object.keys(this.data.removed || {}).filter(n => this.data.removed[n].class_type == className && !workflow[n]) : [];
        let sameClass = Object.keys(workflow).filter(n => workflow[n].class_type == className);
        let isNew = created.has(id);
        let candidates = sameClass.filter(n => created.has(n) == isNew);
        if (!isNew) {
            candidates = candidates.concat(removed);
        }
        candidates.sort((a, b) => this.compareIds(a, b));
        let selector = flyPatchSyntax.nameText(className) + (isNew ? '(new)' : '');
        if (candidates.length > 1 || (!isNew && sameClass.length > candidates.length - removed.length)) {
            let position = candidates.indexOf(id);
            selector += position == 0 ? '[first]' : (position == candidates.length - 1 ? '[last]' : `[${position}]`);
        }
        return selector;
    }

    /** The '.member' text for an output of a node: its name when that's a plain identifier, otherwise its index. */
    outputMember(id, index) {
        let classes = this.getClasses() || {};
        let info = classes[this.graph.workflow[id].class_type];
        let name = info && info.o[index] ? info.o[index][0] : null;
        return name && flyPatchSyntax.isPlainName(name) ? name : `${index}`;
    }

    /** The Comfy type of a node's output, or null if unknown. */
    outputType(id, index) {
        let classes = this.getClasses() || {};
        let info = classes[this.graph.workflow[id].class_type];
        return info && info.o[index] ? info.o[index][1] : null;
    }

    /** HTML for a node the patch removed. */
    removedNodeHtml(id, node) {
        let inputs = node.inputs || {};
        let summary = Object.keys(inputs).slice(0, 4).map(n => `${n}=${this.formatValue(inputs[n], 20)}`);
        return `<div class="flypatch-wf-node flypatch-box flypatch-edge flypatch-state-removed flypatch-tone-error" data-id="${escapeHtmlNoBr(id)}"><div class="flypatch-row flypatch-wf-head"><span class="flypatch-wf-caret"> </span><span class="flypatch-muted flypatch-wf-index">–</span><span class="flypatch-title">${escapeHtmlNoBr(node.class_type)}</span><span class="flypatch-muted flypatch-mono">#${escapeHtmlNoBr(id)}</span><span class="flypatch-badge flypatch-tone-error">removed</span><span class="flypatch-muted flypatch-mono flypatch-ellipsis">${escapeHtmlNoBr(summary.join('  '))}</span></div></div>`;
    }

    /**
     * Highlights the nodes a script line works on.
     * @param highlight {affected: Set, referenced: Set} of node IDs, or null to clear.
     */
    setLineHighlight(highlight) {
        this.lineHighlight = highlight;
        this.applyLineHighlight();
    }

    /** Applies the current line highlight classes to the rendered rows (removed-node rows included). */
    applyLineHighlight() {
        for (let row of this.list.querySelectorAll('.flypatch-line-affected, .flypatch-line-ref, .flypatch-hover')) {
            row.classList.remove('flypatch-line-affected', 'flypatch-line-ref', 'flypatch-hover');
        }
        let highlight = this.lineHighlight;
        let hover = this.hoverIds;
        for (let row of this.list.querySelectorAll('.flypatch-wf-node')) {
            if (hover && hover.has(row.dataset.id) && !row.classList.contains('flypatch-state-removed')) {
                row.classList.add('flypatch-hover');
            }
            if (!highlight) {
                continue;
            }
            if (highlight.affected.has(row.dataset.id)) {
                row.classList.add('flypatch-line-affected');
            }
            else if (highlight.referenced.has(row.dataset.id)) {
                row.classList.add('flypatch-line-ref');
            }
        }
    }

    /**
     * Highlights the nodes a selector or name under the mouse in the script stands for.
     * @param ids Set of node IDs, or null to clear.
     */
    setHoverHighlight(ids) {
        this.hoverIds = ids;
        this.applyLineHighlight();
    }

    /** Scrolls to the first row highlighted for the cursor's line, if any. */
    scrollToLineHighlight() {
        let row = this.list.querySelector('.flypatch-line-affected') || this.list.querySelector('.flypatch-line-ref');
        if (row) {
            row.scrollIntoView({ block: 'center', behavior: 'smooth' });
        }
    }

    /** Hides rows that don't match the filter. */
    applyFilter() {
        this.ghostCache = null;
        this.applyLineHighlight();
        for (let row of this.list.querySelectorAll('.flypatch-wf-node')) {
            let show = this.filter.length == 0 || row.querySelector('.flypatch-wf-head').textContent.toLowerCase().includes(this.filter);
            row.style.display = show ? '' : 'none';
        }
        this.drawLinks();
    }

    /** Gets the row element for a node ID (excluding removed rows). */
    rowFor(id) {
        for (let row of this.list.querySelectorAll('.flypatch-wf-node:not(.flypatch-state-removed)')) {
            if (row.dataset.id == id) {
                return row;
            }
        }
        return null;
    }

    /**
     * Finds where a link attaches to a node row: the specific input/output line if the node is expanded, otherwise the node header.
     * Returns {x, y, sub} in list coordinates (x is the gutter edge for headers, or just left of the port name for expanded lines), or null if the row is hidden.
     * @param row The node row element.
     * @param selector CSS selector of the port line inside the expanded body (eg [data-input="model"]), or null.
     * @param role 'in' or 'out': on a collapsed header, inputs attach slightly above the middle and outputs slightly below, so links look like they go into the node and come out of it.
     */
    anchorFor(row, selector, role) {
        if (!row || row.style.display == 'none') {
            return null;
        }
        let listRect = this.list.getBoundingClientRect();
        let sub = selector && row.classList.contains('flypatch-expanded') ? row.querySelector(`.flypatch-wf-body ${selector}`) : null;
        if (sub) {
            let name = sub.querySelector('.flypatch-wf-name') || sub;
            let rect = name.getBoundingClientRect();
            return { x: rect.left - listRect.left - 3, y: rect.top - listRect.top + rect.height / 2, sub: sub };
        }
        let head = row.querySelector('.flypatch-wf-head');
        let rect = head.getBoundingClientRect();
        let shift = role == 'in' ? -this.headerPortOffset : (role == 'out' ? this.headerPortOffset : 0);
        return { x: this.gutter - 2, y: rect.top - listRect.top + rect.height / 2 + shift, sub: null };
    }

    /**
     * Builds an SVG path from one anchor to another along the left gutter.
     * Expanded port lines get a straight horizontal segment between the gutter and the port. Header ends get a tilted control point,
     * so the line leaves/enters the header at an angle (and the arrowhead, which follows the line's direction, tilts with it).
     */
    arcPath(start, end) {
        let g = this.gutter - 2;
        let dy = end.y - start.y;
        let bulge = Math.min(g - 6, 10 + Math.abs(dy) * 0.12);
        let tilt = Math.min(bulge * 0.8, Math.abs(dy) / 3) * Math.sign(dy);
        let startIsPort = start.x > g + 0.5;
        let endIsPort = end.x > g + 0.5;
        let c1 = startIsPort ? `${g - bulge} ${start.y}` : `${g - bulge * 0.7} ${start.y + tilt}`;
        let c2 = endIsPort ? `${g - bulge} ${end.y}` : `${g - bulge * 0.7} ${end.y - tilt}`;
        let d = `M ${start.x} ${start.y}`;
        if (startIsPort) {
            d += ` L ${g} ${start.y}`;
        }
        d += ` C ${c1}, ${c2}, ${g} ${end.y}`;
        if (endIsPort) {
            d += ` L ${end.x} ${end.y}`;
        }
        return d;
    }

    /** Works out the endpoints of one link (output 'outIndex' of fromId into input 'inputName' of toId). Returns null if either end isn't visible. */
    linkGeometry(fromId, outIndex, toId, inputName) {
        if (fromId == toId) {
            return null;
        }
        let fromRow = this.rowFor(fromId);
        let toRow = this.rowFor(toId);
        let start = this.anchorFor(fromRow, `[data-output="${outIndex}"]`, 'out');
        let end = this.anchorFor(toRow, `[data-input="${CSS.escape(inputName)}"]`, 'in');
        if (!start || !end) {
            return null;
        }
        return { start: start, end: end, fromRow: fromRow, toRow: toRow };
    }

    /** The Comfy data type carried by a link: the source's output type, else the destination's input type, else null. */
    linkType(fromId, outIndex, toId, inputName) {
        let classes = this.getClasses() || {};
        let workflow = this.graph.workflow;
        let fromInfo = workflow[fromId] ? classes[workflow[fromId].class_type] : null;
        if (fromInfo && fromInfo.o[outIndex]) {
            return fromInfo.o[outIndex][1];
        }
        let toInfo = workflow[toId] ? classes[workflow[toId].class_type] : null;
        let input = toInfo ? toInfo.i.find(i => i[0] == inputName) : null;
        return input ? input[1] : null;
    }

    /** A small dot in a data type's color, with the type as tooltip. */
    typeDot(type) {
        return `<span class="flypatch-wf-type-dot" style="background: ${this.typeColor(type)}" title="${escapeHtmlNoBr(type || 'unknown type')}"></span>`;
    }

    /** Line color for a Comfy data type (ComfyUI's default link colors), with a neutral fallback for unknown types. */
    typeColor(type) {
        return flyPatchTypeColors[type] || flyPatchTypeColors['*'];
    }

    /** Returns the ID of an arrowhead marker in the given color, remembering it so drawLinks can define it. */
    markerFor(color, used) {
        used.add(color);
        return `flypatch-arrow-${color.replace('#', '')}`;
    }

    /**
     * SVG markup for the always-on arcs that show the rough flow, one color per data type. Outputs of nodes with more than one link are skipped
     * to keep it readable, except links to the very next node down; for those (and links whose other end is filtered out), only the part inside
     * an expanded node is drawn (see stubPaths), so its input or output line doesn't look unconnected. Cached until the layout changes.
     */
    ghostPaths() {
        if (this.ghostCache != null) {
            return this.ghostCache;
        }
        let paths = '';
        let colors = new Set();
        let drawn = new Set();
        // The next visible node down for each node: links to it are always shown, since they're short and common in serial chains.
        let nextVisible = {};
        let previous = null;
        for (let id of this.graph.order) {
            let row = this.rowFor(id);
            if (row && row.style.display != 'none') {
                if (previous != null) {
                    nextVisible[previous] = id;
                }
                previous = id;
            }
        }
        for (let id of this.graph.order) {
            let consumers = this.graph.consumers[id] || [];
            let busy = consumers.length > this.maxGhostOutputs;
            for (let c of consumers) {
                if (id == c.dst) {
                    continue;
                }
                let color = this.typeColor(this.linkType(id, c.index, c.dst, c.input));
                let link = busy && c.dst != nextVisible[id] ? null : this.linkGeometry(id, c.index, c.dst, c.input);
                if (!link) {
                    paths += this.stubPaths(id, c.index, c.dst, c.input, color, colors, drawn);
                    continue;
                }
                let d = this.arcPath(link.start, link.end);
                if (drawn.has(d)) {
                    continue;
                }
                drawn.add(d);
                paths += `<path class="flypatch-wf-arc flypatch-arc-ghost" d="${d}" style="stroke: ${color}" marker-end="url(#${this.markerFor(color, colors)})"/>`;
            }
        }
        this.ghostCache = { paths: paths, colors: colors };
        return this.ghostCache;
    }

    /**
     * SVG markup for the parts of a link inside expanded nodes, for a link whose arc isn't drawn: from its output line out to the gutter, and from
     * the gutter into its input line (with the arrowhead), the same pieces a full arc starts and ends with. Collapsed ends get nothing.
     * @param color The link's line color.
     * @param colors Set of colors used, for drawLinks' arrowhead markers.
     * @param drawn Set of path data drawn so far, so several links from one output draw its piece once.
     */
    stubPaths(fromId, outIndex, toId, inputName, color, colors, drawn) {
        let g = this.gutter - 2;
        let pieces = [];
        let fromRow = this.rowFor(fromId);
        let start = fromRow && fromRow.classList.contains('flypatch-expanded') ? this.anchorFor(fromRow, `[data-output="${outIndex}"]`, 'out') : null;
        if (start && start.sub) {
            pieces.push({ d: `M ${start.x} ${start.y} L ${g} ${start.y}`, arrow: false });
        }
        let toRow = this.rowFor(toId);
        let end = toRow && toRow.classList.contains('flypatch-expanded') ? this.anchorFor(toRow, `[data-input="${CSS.escape(inputName)}"]`, 'in') : null;
        if (end && end.sub) {
            pieces.push({ d: `M ${g} ${end.y} L ${end.x} ${end.y}`, arrow: true });
        }
        let paths = '';
        for (let piece of pieces) {
            if (drawn.has(piece.d)) {
                continue;
            }
            drawn.add(piece.d);
            let marker = piece.arrow ? ` marker-end="url(#${this.markerFor(color, colors)})"` : '';
            paths += `<path class="flypatch-wf-arc flypatch-arc-ghost" d="${piece.d}" style="stroke: ${color}"${marker}/>`;
        }
        return paths;
    }

    /** Draws the ghost arcs (faded while a node is hovered), plus highlighted arcs (in their data type colors) for the hovered node's inputs and outputs. Links attach to the exact input/output lines of expanded nodes. */
    drawLinks() {
        let svg = this.list.querySelector('.flypatch-wf-arcs');
        if (!svg) {
            return;
        }
        svg.setAttribute('height', `${this.list.scrollHeight}`);
        svg.setAttribute('width', `${this.list.clientWidth}`);
        if (!this.graph) {
            svg.innerHTML = '';
            return;
        }
        let ghost = this.ghostPaths();
        let colors = new Set(ghost.colors);
        let ghosts = `<g class="flypatch-ghosts${this.hovered ? ' flypatch-ghosts-dim' : ''}">${ghost.paths}</g>`;
        let hoveredRow = this.hovered ? this.rowFor(this.hovered) : null;
        let paths = '';
        if (hoveredRow) {
            let drawn = new Set();
            let addArc = (kind, fromId, outIndex, toId, inputName) => {
                let link = this.linkGeometry(fromId, outIndex, toId, inputName);
                if (!link) {
                    return;
                }
                let d = this.arcPath(link.start, link.end);
                if (drawn.has(d)) {
                    return;
                }
                drawn.add(d);
                // Solid line and arrowhead in the link's data type color (the same color as its ghost line, a bit thicker; the ghosts fade meanwhile).
                let typeColor = this.typeColor(this.linkType(fromId, outIndex, toId, inputName));
                paths += `<path class="flypatch-wf-arc flypatch-arc-hot" d="${d}" style="stroke: ${typeColor}" marker-end="url(#${this.markerFor(typeColor, colors)})"/>`;
            };
            for (let s of this.graph.sources[this.hovered] || []) {
                addArc('in', s.src, s.index, this.hovered, s.input);
            }
            for (let c of this.graph.consumers[this.hovered] || []) {
                addArc('out', this.hovered, c.index, c.dst, c.input);
            }
        }
        let markers = '';
        for (let color of colors) {
            markers += `<marker id="flypatch-arrow-${color.replace('#', '')}" viewBox="0 0 8 8" refX="7" refY="4" markerWidth="7" markerHeight="7" markerUnits="userSpaceOnUse" orient="auto"><path d="M0,0.5 L8,4 L0,7.5 z" style="fill: ${color}"/></marker>`;
        }
        svg.innerHTML = `<defs>${markers}</defs>${ghosts}${paths}`;
    }

    /** Handles clicks: expand/collapse on the header, jump on links. */
    onClick(e) {
        let copy = e.target.closest('.flypatch-wf-copy');
        if (copy) {
            e.preventDefault();
            e.stopPropagation();
            this.copyToClipboard(copy.dataset.copy);
            // A green check for a moment.
            copy.classList.add('flypatch-tone-ok');
            let original = copy.innerHTML;
            copy.innerHTML = `<svg viewBox="0 0 24 24" width="13" height="13" aria-hidden="true"><path fill="currentColor" d="M9 16.2L4.8 12l-1.4 1.4L9 19 21 7l-1.4-1.4L9 16.2z"/></svg>`;
            setTimeout(() => {
                copy.classList.remove('flypatch-tone-ok');
                copy.innerHTML = original;
            }, 900);
            return;
        }
        let wrench = e.target.closest('.flypatch-wf-wrench');
        if (wrench) {
            e.preventDefault();
            e.stopPropagation();
            let row = wrench.closest('.flypatch-wf-node');
            if (this.onWrench && row) {
                this.onWrench({ kind: wrench.dataset.kind, id: row.dataset.id, input: wrench.dataset.name, index: wrench.dataset.index == null ? null : parseInt(wrench.dataset.index) }, wrench);
            }
            return;
        }
        let hookButton = e.target.closest('.flypatch-wf-hookbtn');
        if (hookButton) {
            e.preventDefault();
            e.stopPropagation();
            let row = hookButton.closest('.flypatch-wf-node');
            if (this.onHook && row) {
                this.onHook({ kind: hookButton.dataset.kind, id: row.dataset.id, index: hookButton.dataset.index == null ? null : parseInt(hookButton.dataset.index) }, hookButton);
            }
            return;
        }
        let link = e.target.closest('.flypatch-wf-link');
        if (link) {
            e.preventDefault();
            this.jumpTo(link.dataset.target);
            return;
        }
        let head = e.target.closest('.flypatch-wf-head');
        if (!head) {
            return;
        }
        let row = head.closest('.flypatch-wf-node');
        if (row.classList.contains('flypatch-state-removed')) {
            return;
        }
        let id = row.dataset.id;
        if (this.expanded.has(id)) {
            this.expanded.delete(id);
        }
        else {
            this.expanded.add(id);
        }
        let scroll = this.container.scrollTop;
        this.render();
        this.container.scrollTop = scroll;
        this.hovered = id;
        this.drawLinks();
    }

    /** Scrolls to a node and flashes it. */
    jumpTo(id) {
        let row = this.rowFor(id);
        if (!row) {
            return;
        }
        if (row.style.display == 'none') {
            this.filter = '';
            this.applyFilter();
        }
        row.scrollIntoView({ block: 'center', behavior: 'smooth' });
        row.classList.remove('flypatch-flashing');
        void row.offsetWidth;
        row.classList.add('flypatch-flashing');
    }

    /** Counts for the toolbar: {nodes, created, changed, rewired, removed}. A node with both value and connection changes counts as changed only. */
    stats() {
        if (!this.data) {
            return null;
        }
        let workflow = this.mode == 'patched' ? this.data.patched : this.data.original;
        return {
            nodes: workflow ? Object.keys(workflow).length : 0,
            created: (this.data.created || []).length,
            changed: Object.keys(this.data.changed || {}).length,
            rewired: Object.keys(this.data.rewired || {}).filter(id => !(this.data.changed || {})[id]).length,
            removed: Object.keys(this.data.removed || {}).length
        };
    }
}
