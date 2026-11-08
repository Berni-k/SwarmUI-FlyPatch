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
        this.gutter = 44;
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
            let id = row && !row.classList.contains('fp-state-removed') ? row.dataset.id : null;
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
        return `<a class="flypatch-wf-link" data-target="${escapeHtmlNoBr(id)}">#${escapeHtmlNoBr(id)} ${escapeHtmlNoBr(cls)}${suffix ? '.' + escapeHtmlNoBr(suffix) : ''}</a>`;
    }

    /** Renders the whole list. */
    render() {
        let data = this.data;
        this.hovered = null;
        if (!data) {
            this.list.innerHTML = `<div class="flypatch-wf-empty">No preview yet.</div>`;
            return;
        }
        let patchedMode = this.mode == 'patched';
        let workflow = patchedMode ? data.patched : data.original;
        if (!workflow) {
            let reason = patchedMode ? (data.patch_error || 'No patched workflow.') : (data.original_error || 'No workflow.');
            this.list.innerHTML = `<div class="flypatch-wf-empty">${escapeHtml(reason)}</div>`;
            this.graph = null;
            return;
        }
        let graph = this.buildGraph(workflow);
        this.graph = graph;
        let created = new Set(patchedMode ? (data.created || []) : []);
        let changed = patchedMode ? (data.changed || {}) : {};
        let html = `<svg class="flypatch-wf-arcs" width="${this.gutter}"></svg>`;
        let index = 0;
        for (let id of graph.order) {
            index++;
            let state = created.has(id) ? 'created' : (changed[id] ? 'changed' : 'normal');
            html += this.nodeHtml(graph, id, index, state, new Set(changed[id] || []));
        }
        let removed = patchedMode ? Object.keys(data.removed || {}) : [];
        if (removed.length > 0) {
            html += `<div class="flypatch-wf-section-title">Removed by the patch</div>`;
            for (let id of removed.sort((a, b) => this.compareIds(a, b))) {
                html += this.removedNodeHtml(id, data.removed[id]);
            }
        }
        this.list.innerHTML = html;
        this.list.style.paddingLeft = `${this.gutter}px`;
        this.applyFilter();
    }

    /** HTML for one node row. */
    nodeHtml(graph, id, index, state, changedInputs) {
        let node = graph.workflow[id];
        let inputs = node.inputs || {};
        let summary = [];
        for (let name of Object.keys(inputs)) {
            if (!this.isLink(inputs[name], graph.workflow) && summary.length < 4) {
                summary.push(`${name}=${this.formatValue(inputs[name], 28)}`);
            }
        }
        let badge = state == 'created' ? '<span class="flypatch-wf-badge fp-badge-created">new</span>' : (state == 'changed' ? '<span class="flypatch-wf-badge fp-badge-changed">changed</span>' : '');
        let expanded = this.expanded.has(id);
        let html = `<div class="flypatch-wf-node fp-state-${state}${expanded ? ' fp-expanded' : ''}" data-id="${escapeHtmlNoBr(id)}">`;
        html += `<div class="flypatch-wf-head"><span class="flypatch-wf-caret">${expanded ? '▾' : '▸'}</span><span class="flypatch-wf-index">${index}</span><span class="flypatch-wf-class">${escapeHtmlNoBr(node.class_type)}</span><span class="flypatch-wf-id">#${escapeHtmlNoBr(id)}</span>${badge}<span class="flypatch-wf-summary">${escapeHtmlNoBr(summary.join('  '))}</span></div>`;
        if (expanded) {
            html += this.bodyHtml(graph, id, changedInputs);
        }
        html += '</div>';
        return html;
    }

    /** HTML for an expanded node's inputs and outputs. */
    bodyHtml(graph, id, changedInputs) {
        let node = graph.workflow[id];
        let inputs = node.inputs || {};
        let html = '<div class="flypatch-wf-body">';
        let names = Object.keys(inputs);
        if (names.length > 0) {
            html += '<div class="flypatch-wf-subtitle">Inputs</div>';
        }
        for (let name of names) {
            let value = inputs[name];
            let valueHtml;
            if (this.isLink(value, graph.workflow)) {
                let src = `${value[0]}`;
                valueHtml = `← ${this.linkHtml(graph.workflow, src, this.outputName(graph.workflow[src].class_type, value[1]))}`;
            }
            else {
                valueHtml = `<span class="flypatch-wf-value">${escapeHtmlNoBr(this.formatValue(value, 0))}</span>`;
            }
            html += `<div class="flypatch-wf-row${changedInputs.has(name) ? ' fp-input-changed' : ''}"><span class="flypatch-wf-name">${escapeHtmlNoBr(name)}</span><span class="flypatch-wf-val">${valueHtml}</span></div>`;
        }
        for (let name of changedInputs) {
            if (!(name in inputs)) {
                html += `<div class="flypatch-wf-row fp-input-changed"><span class="flypatch-wf-name">${escapeHtmlNoBr(name)}</span><span class="flypatch-wf-val"><i>(removed)</i></span></div>`;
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
            html += '<div class="flypatch-wf-subtitle">Outputs</div>';
        }
        for (let i = 0; i < outputCount; i++) {
            let users = byIndex[i] || [];
            let label = this.outputName(node.class_type, i) + (info ? ` (${info.o[i][1]})` : '');
            let usersHtml = users.length == 0 ? '<i>unused</i>' : users.map(u => `→ ${this.linkHtml(graph.workflow, u.dst, u.input)}`).join('<br>');
            html += `<div class="flypatch-wf-row"><span class="flypatch-wf-name">${escapeHtmlNoBr(label)}</span><span class="flypatch-wf-val">${usersHtml}</span></div>`;
        }
        html += '</div>';
        return html;
    }

    /** HTML for a node the patch removed. */
    removedNodeHtml(id, node) {
        let inputs = node.inputs || {};
        let summary = Object.keys(inputs).slice(0, 4).map(n => `${n}=${this.formatValue(inputs[n], 20)}`);
        return `<div class="flypatch-wf-node fp-state-removed" data-id="${escapeHtmlNoBr(id)}"><div class="flypatch-wf-head"><span class="flypatch-wf-caret"> </span><span class="flypatch-wf-index">–</span><span class="flypatch-wf-class">${escapeHtmlNoBr(node.class_type)}</span><span class="flypatch-wf-id">#${escapeHtmlNoBr(id)}</span><span class="flypatch-wf-badge fp-badge-removed">removed</span><span class="flypatch-wf-summary">${escapeHtmlNoBr(summary.join('  '))}</span></div></div>`;
    }

    /** Hides rows that don't match the filter. */
    applyFilter() {
        for (let row of this.list.querySelectorAll('.flypatch-wf-node')) {
            let show = this.filter.length == 0 || row.querySelector('.flypatch-wf-head').textContent.toLowerCase().includes(this.filter);
            row.style.display = show ? '' : 'none';
        }
        this.drawLinks();
    }

    /** Gets the row element for a node ID (excluding removed rows). */
    rowFor(id) {
        for (let row of this.list.querySelectorAll('.flypatch-wf-node:not(.fp-state-removed)')) {
            if (row.dataset.id == id) {
                return row;
            }
        }
        return null;
    }

    /** Draws link arcs between the hovered node and its sources (left/blue) and consumers (orange). */
    drawLinks() {
        let svg = this.list.querySelector('.flypatch-wf-arcs');
        for (let row of this.list.querySelectorAll('.fp-rel-in, .fp-rel-out, .fp-hovered')) {
            row.classList.remove('fp-rel-in', 'fp-rel-out', 'fp-hovered');
        }
        if (!svg) {
            return;
        }
        svg.innerHTML = '';
        svg.setAttribute('height', `${this.list.scrollHeight}`);
        if (!this.hovered || !this.graph) {
            return;
        }
        let hoveredRow = this.rowFor(this.hovered);
        if (!hoveredRow) {
            return;
        }
        hoveredRow.classList.add('fp-hovered');
        let yOf = row => row.offsetTop + row.querySelector('.flypatch-wf-head').offsetHeight / 2;
        let y0 = yOf(hoveredRow);
        let x = this.gutter - 4;
        let paths = '';
        let drawn = new Set();
        let addArc = (otherId, kind) => {
            let key = `${kind}:${otherId}`;
            if (drawn.has(key) || otherId == this.hovered) {
                return;
            }
            drawn.add(key);
            let row = this.rowFor(otherId);
            if (!row || row.style.display == 'none') {
                return;
            }
            row.classList.add(kind == 'in' ? 'fp-rel-in' : 'fp-rel-out');
            let y1 = yOf(row);
            let bulge = Math.min(x - 4, 10 + Math.abs(y1 - y0) * 0.12);
            let from = kind == 'in' ? y1 : y0;
            let to = kind == 'in' ? y0 : y1;
            paths += `<path class="flypatch-wf-arc fp-arc-${kind}" d="M ${x} ${from} C ${x - bulge} ${from}, ${x - bulge} ${to}, ${x} ${to}" marker-end="url(#flypatch-arrow-${kind})"/>`;
        };
        for (let s of this.graph.sources[this.hovered] || []) {
            addArc(s.src, 'in');
        }
        for (let c of this.graph.consumers[this.hovered] || []) {
            addArc(c.dst, 'out');
        }
        svg.innerHTML = `<defs><marker id="flypatch-arrow-in" viewBox="0 0 6 6" refX="5" refY="3" markerWidth="6" markerHeight="6" orient="auto"><path d="M0,0 L6,3 L0,6 z" class="fp-arrow-in"/></marker><marker id="flypatch-arrow-out" viewBox="0 0 6 6" refX="5" refY="3" markerWidth="6" markerHeight="6" orient="auto"><path d="M0,0 L6,3 L0,6 z" class="fp-arrow-out"/></marker></defs>${paths}`;
    }

    /** Handles clicks: expand/collapse on the header, jump on links. */
    onClick(e) {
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
        if (row.classList.contains('fp-state-removed')) {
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
        row.classList.remove('fp-flash');
        void row.offsetWidth;
        row.classList.add('fp-flash');
    }

    /** Counts for the toolbar: {nodes, created, changed, removed}. */
    stats() {
        if (!this.data) {
            return null;
        }
        let workflow = this.mode == 'patched' ? this.data.patched : this.data.original;
        return {
            nodes: workflow ? Object.keys(workflow).length : 0,
            created: (this.data.created || []).length,
            changed: Object.keys(this.data.changed || {}).length,
            removed: Object.keys(this.data.removed || {}).length
        };
    }
}
