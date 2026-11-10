/** The FlyPatch editor: a large modal with a highlighted script editor, saved-script handling, and a live workflow preview. */
class FlyPatchEditor {
    constructor() {
        /** The modal element, built on first open. */
        this.modal = null;
        /** The script being edited: {text, name, savedText, apply(text, name)} (see open). */
        this.target = null;
        /** Name of the saved script currently open, or '' for a new script. */
        this.currentFile = '';
        /** Text of the current file as last loaded/saved (for the unsaved-changes marker). */
        this.fileText = '';
        /** Node class info from the server, or null until loaded. */
        this.nodeClasses = null;
        /** Debounce timer for live previews. */
        this.previewTimer = null;
        /** Sequence number of the latest preview request (older responses are ignored). */
        this.previewSeq = 0;
        /** Line of the current error, or 0. */
        this.errorLine = 0;
        /** Fingerprints of big input values (images, videos) the server already has from earlier previews. */
        this.sentFingerprints = new Set();
    }

    /** Builds the modal DOM. */
    build() {
        let html = `
        <div class="modal flypatch-modal" tabindex="-1" role="dialog" id="flypatch_editor_modal" data-bs-backdrop="static" data-bs-keyboard="false">
            <div class="modal-dialog flypatch-modal-dialog" role="document">
                <div class="modal-content flypatch-modal-content">
                    <div class="flypatch-topbar">
                        <span class="flypatch-title">FlyPatch Editor</span>
                        <select class="flypatch-file-select" title="Saved scripts. Choose one to load it, or (New script) to start a new one."></select>
                        <input type="text" class="auto-input-text flypatch-name-input" placeholder="New script name..." title="Name for the new script. Use / for subfolders.">
                        <button class="basic-button flypatch-save-button" title="Save to disk (Ctrl+S)">Save</button>
                        <button class="basic-button flypatch-saveas-button" title="Save as a new script">Save As</button>
                        <button class="basic-button flypatch-delete-button" title="Delete this saved script">Delete</button>
                        <span class="flypatch-file-status"></span>
                        <span class="flypatch-spacer"></span>
                        <button class="basic-button flypatch-apply-button" title="Put this script into the FlyPatch Script parameter and close">Apply &amp; Close</button>
                        <button class="basic-button flypatch-close-button" title="Close without changing the parameter">Close</button>
                    </div>
                    <div class="flypatch-panes">
                        <div class="flypatch-left">
                            <div class="flypatch-editor-area">
                                <div class="flypatch-gutter"><div class="flypatch-gutter-inner"></div></div>
                                <div class="flypatch-editor-host"><textarea class="flypatch-editor-textarea" wrap="off" spellcheck="false" autocomplete="off" placeholder="# Type your FlyPatch script here"></textarea></div>
                            </div>
                            <div class="flypatch-messages"></div>
                        </div>
                        <div class="flypatch-right">
                            <div class="flypatch-wf-toolbar">
                                <label class="flypatch-live-label" title="Show the workflow with the patch applied (untick to see Swarm's original workflow)"><input type="checkbox" class="flypatch-patched-check" checked> Patched</label>
                                <label class="flypatch-live-label" title="Re-generate the preview shortly after each edit"><input type="checkbox" class="flypatch-live-check" checked> Live</label>
                                <button class="basic-button flypatch-refresh-button" title="Re-generate the preview (Ctrl+Enter)">Refresh</button>
                                <input type="text" class="auto-input-text flypatch-wf-filter" placeholder="Filter nodes...">
                                <span class="flypatch-wf-stats"></span>
                                <span class="flypatch-line-info" title="Nodes the line at the cursor works on (click to scroll to them)"></span>
                            </div>
                            <div class="flypatch-wf-scroll"></div>
                            <div class="flypatch-wf-footer">
                                <button class="basic-button flypatch-add-node-button" title="Search for a node class and insert a line that creates it">+ Add node</button>
                                <button class="basic-button flypatch-diff-button" title="Compare a workflow you changed in ComfyUI with Swarm's, and get a patch for the differences">Diff workflow</button>
                                <button class="basic-button flypatch-comfy-button" title="Load the workflow shown here (patched or original) into the Comfy Workflow tab">To ComfyUI</button>
                                <span class="flypatch-wf-hint">Tip: the wrench on a node, input or output inserts a patch line for it at the cursor.</span>
                            </div>
                        </div>
                    </div>
                </div>
            </div>
        </div>`;
        let holder = document.createElement('div');
        holder.innerHTML = html;
        this.modal = holder.firstElementChild;
        document.body.appendChild(this.modal);
        let q = sel => this.modal.querySelector(sel);
        this.fileSelect = q('.flypatch-file-select');
        this.nameInput = q('.flypatch-name-input');
        this.fileStatus = q('.flypatch-file-status');
        this.textarea = q('.flypatch-editor-textarea');
        this.gutterInner = q('.flypatch-gutter-inner');
        this.messages = q('.flypatch-messages');
        this.statsElem = q('.flypatch-wf-stats');
        this.liveCheck = q('.flypatch-live-check');
        this.autocomplete = new FlyPatchAutocomplete(this.textarea, q('.flypatch-editor-host'), () => this.nodeClasses, () => this.workflowClasses());
        this.highlight = new FlyPatchHighlightBox(this.textarea, () => this.onTextChanged());
        this.autocomplete.host = this.highlight.wrap;
        this.highlight.wrap.appendChild(this.autocomplete.popup);
        this.codeKeys = new FlyPatchCodeKeys(this.textarea, () => this.autocomplete.isOpen());
        this.view = new FlyPatchWorkflowView(q('.flypatch-wf-scroll'), () => this.nodeClasses);
        this.snippets = new FlyPatchSnippets(this);
        this.menu = new FlyPatchMenu(this.modal);
        this.picker = new FlyPatchNodePicker(this.modal, this.snippets);
        this.view.onWrench = (target, button) => {
            this.picker.close();
            this.menu.show(button, this.snippets.actionsFor(target), code => this.insertSnippet(code));
        };
        q('.flypatch-add-node-button').addEventListener('click', e => {
            this.menu.close();
            if (this.picker.isOpen()) {
                this.picker.close();
                return;
            }
            if (!this.hasNodeInfo()) {
                this.loadNodeInfo(() => {
                    if (this.picker.isOpen()) {
                        this.picker.update();
                    }
                });
            }
            this.picker.show(e.currentTarget, code => this.insertSnippet(code));
        });
        this.diffDialog = new FlyPatchDiffDialog(this);
        q('.flypatch-diff-button').addEventListener('click', () => {
            this.menu.close();
            this.picker.close();
            this.diffDialog.open();
        });
        q('.flypatch-comfy-button').addEventListener('click', () => this.sendToComfy());
        /** True once the user has placed the caret in the editor (otherwise snippets go at the end). */
        this.caretKnown = false;
        for (let eventName of ['mouseup', 'keyup']) {
            this.textarea.addEventListener(eventName, () => {
                this.caretKnown = true;
            });
        }
        /** Element showing what the cursor's line works on. */
        this.lineInfo = q('.flypatch-line-info');
        this.lineInfo.addEventListener('click', () => this.view.scrollToLineHighlight());
        for (let eventName of ['mouseup', 'keyup', 'input', 'focus']) {
            this.textarea.addEventListener(eventName, () => this.scheduleLineHighlight());
        }
        document.addEventListener('selectionchange', () => {
            if (document.activeElement == this.textarea) {
                this.scheduleLineHighlight();
            }
        });
        this.textarea.addEventListener('scroll', () => {
            this.gutterInner.style.transform = `translateY(${-this.textarea.scrollTop}px)`;
        });
        this.textarea.addEventListener('keydown', e => this.onEditorKey(e));
        this.textarea.addEventListener('mousemove', e => this.onEditorHover(e));
        this.textarea.addEventListener('mouseleave', () => this.view.setHoverHighlight(null));
        this.textarea.addEventListener('input', () => this.view.setHoverHighlight(null));
        this.fileSelect.addEventListener('change', () => this.onFileSelected());
        q('.flypatch-save-button').addEventListener('click', () => this.save(false));
        q('.flypatch-saveas-button').addEventListener('click', () => this.save(true));
        q('.flypatch-delete-button').addEventListener('click', () => this.deleteFile());
        q('.flypatch-apply-button').addEventListener('click', () => this.apply());
        q('.flypatch-close-button').addEventListener('click', () => this.close());
        q('.flypatch-refresh-button').addEventListener('click', () => this.runPreview());
        q('.flypatch-wf-filter').addEventListener('input', e => this.view.setFilter(e.target.value));
        this.patchedCheck = q('.flypatch-patched-check');
        this.patchedCheck.addEventListener('change', () => {
            this.view.setMode(this.patchedCheck.checked ? 'patched' : 'original');
            this.updateStats();
        });
        this.messages.addEventListener('click', e => {
            let item = e.target.closest('[data-line]');
            if (item && parseInt(item.dataset.line) > 0) {
                this.goToLine(parseInt(item.dataset.line));
            }
        });
    }

    /**
     * Opens the editor for one script of the FlyPatch list.
     * @param target {text, name, savedText, apply(text, name)}: the script's text, the saved script it came from ('' if none) and that file's text
     * (to tell whether it's been changed), and what 'Apply & Close' calls with the edited text and the saved script it now matches.
     */
    open(target) {
        if (!this.modal) {
            this.build();
        }
        this.target = target;
        this.lastGoodPreview = null;
        this.previewIsStale = false;
        let kept = this.kept;
        this.kept = null;
        if (kept && kept.targetText == target.text) {
            // Back from 'To ComfyUI': continue where the editor was.
            this.setText(kept.text);
            this.currentFile = kept.file;
            this.fileText = kept.fileText;
        }
        else {
            this.setText(target.text);
            this.currentFile = target.name || '';
            this.fileText = target.name ? (target.savedText != null ? target.savedText : target.text) : '';
        }
        this.refreshFileList();
        if (!this.hasNodeInfo()) {
            this.loadNodeInfo();
        }
        $(this.modal).modal('show');
        setTimeout(() => {
            this.highlight.syncStyle();
            this.textarea.focus();
        }, 200);
        this.runPreview();
    }

    /**
     * Inserts a code snippet as new line(s) at the cursor: after the cursor's line (or replacing it, if it's blank), matching its indentation
     * (one level deeper after a line ending in ':'). Without a known cursor position, it goes at the end of the script.
     */
    insertSnippet(code) {
        if (this.snippetOpensBlock(code)) {
            this.insertTopLevelSnippet(code);
            return;
        }
        let ta = this.textarea;
        let value = ta.value;
        let pos = this.caretKnown ? ta.selectionEnd : value.length;
        let lineStart = value.lastIndexOf('\n', pos - 1) + 1;
        let lineEnd = value.indexOf('\n', pos);
        if (lineEnd < 0) {
            lineEnd = value.length;
        }
        let line = value.substring(lineStart, lineEnd);
        let indent = line.match(/^[ \t]*/)[0];
        if (line.replace(/#.*$/, '').trimEnd().endsWith(':')) {
            indent += this.codeKeys.indent;
        }
        let body = code.split('\n').map(l => l.length > 0 ? indent + l : l).join('\n');
        let insertAt;
        let text;
        if (line.trim().length == 0) {
            ta.focus();
            ta.setSelectionRange(lineStart, lineEnd);
            insertAt = lineStart;
            text = body;
        }
        else {
            ta.focus();
            ta.setSelectionRange(lineEnd, lineEnd);
            insertAt = lineEnd;
            text = '\n' + body;
        }
        this.codeKeys.insertText(text);
        let end = insertAt + text.length;
        ta.setSelectionRange(end, end);
        this.caretKnown = true;
        this.scrollToOffset(insertAt + (text.startsWith('\n') ? 1 : 0));
    }

    /** True if a snippet opens an indented block (eg 'splice after X:'), which then gets inserted at the top level. */
    snippetOpensBlock(code) {
        return code.split('\n').some(line => line.replace(/#.*$/, '').trimEnd().endsWith(':'));
    }

    /**
     * Inserts a block snippet at the top level, unindented, after the end of the top-level statement the cursor is in (so it never splits an
     * existing block), separated by a blank line. On a blank top-level line it simply goes there. Without a known cursor it goes at the end.
     */
    insertTopLevelSnippet(code) {
        let ta = this.textarea;
        let value = ta.value;
        let lines = value.split('\n');
        let isBlank = line => line.trim().length == 0 || line.trim().startsWith('#');
        let startsStatement = line => !isBlank(line) && !/^[ \t]/.test(line) && !/^[}\])]/.test(line);
        let cursorLine = this.caretKnown ? value.substring(0, ta.selectionEnd).split('\n').length - 1 : lines.length - 1;
        let lastLine = cursorLine;
        for (let i = cursorLine + 1; i < lines.length && !startsStatement(lines[i]); i++) {
            lastLine = i;
        }
        while (lastLine > cursorLine && lines[lastLine].trim().length == 0) {
            lastLine--;
        }
        let lineStart = lines.slice(0, lastLine).reduce((sum, l) => sum + l.length + 1, 0);
        let lineEnd = lineStart + lines[lastLine].length;
        let nextIsCode = lastLine + 1 < lines.length && lines[lastLine + 1].trim().length > 0;
        let text;
        let codeStart;
        ta.focus();
        if (lines[lastLine].trim().length == 0) {
            let previousIsCode = lastLine > 0 && lines[lastLine - 1].trim().length > 0;
            ta.setSelectionRange(lineStart, lineEnd);
            text = (previousIsCode ? '\n' : '') + code + (nextIsCode ? '\n' : '');
            codeStart = lineStart + (previousIsCode ? 1 : 0);
        }
        else {
            ta.setSelectionRange(lineEnd, lineEnd);
            text = '\n\n' + code + (nextIsCode ? '\n' : '');
            codeStart = lineEnd + 2;
        }
        this.codeKeys.insertText(text);
        let caret = codeStart + code.length;
        ta.setSelectionRange(caret, caret);
        this.caretKnown = true;
        this.scrollToOffset(codeStart);
    }

    /** Scrolls the editor so the line at the given text offset is comfortably in view. */
    scrollToOffset(offset) {
        let ta = this.textarea;
        let lineNumber = ta.value.substring(0, offset).split('\n').length;
        let lineHeight = parseFloat(window.getComputedStyle(ta).lineHeight) || 19;
        let wantedTop = (lineNumber - 1) * lineHeight;
        if (wantedTop < ta.scrollTop || wantedTop > ta.scrollTop + ta.clientHeight - lineHeight * 3) {
            ta.scrollTop = Math.max(0, wantedTop - ta.clientHeight / 3);
        }
    }

    /** Updates the cursor-line highlight on the next animation frame (coalesces bursts of caret events). */
    scheduleLineHighlight() {
        if (this.lineHighlightPending) {
            return;
        }
        this.lineHighlightPending = true;
        requestAnimationFrame(() => {
            this.lineHighlightPending = false;
            this.updateLineHighlight();
        });
    }

    /**
     * The script lines the cursor is "on": its own line, plus the start of a multi-line statement it's inside (eg a node literal spread over lines),
     * plus every line of the block if the line opens one (ends with ':').
     */
    cursorLines() {
        let ta = this.textarea;
        let text = ta.value;
        let pos = ta.selectionStart;
        let lines = text.split('\n');
        let cursorLine = text.substring(0, pos).split('\n').length;
        let result = new Set([cursorLine]);
        let depth = 0;
        let openStart = -1;
        for (let token of flyPatchSyntax.tokenize(text.substring(0, pos))) {
            if (token.type == 'punct' && (token.text == '{' || token.text == '(' || token.text == '[')) {
                if (depth == 0) {
                    openStart = token.start;
                }
                depth++;
            }
            else if (token.type == 'punct' && (token.text == '}' || token.text == ')' || token.text == ']')) {
                depth = Math.max(0, depth - 1);
            }
        }
        if (depth > 0 && openStart >= 0) {
            let startLine = text.substring(0, openStart).split('\n').length;
            for (let i = startLine; i < cursorLine; i++) {
                result.add(i);
            }
        }
        let line = lines[cursorLine - 1] || '';
        if (line.replace(/#.*$/, '').trimEnd().endsWith(':')) {
            let indent = line.match(/^[ \t]*/)[0].length;
            for (let i = cursorLine; i < lines.length; i++) {
                let next = lines[i];
                if (next.trim().length == 0 || next.trim().startsWith('#')) {
                    continue;
                }
                if (next.match(/^[ \t]*/)[0].length <= indent) {
                    break;
                }
                result.add(i + 1);
            }
        }
        return result;
    }

    /** Highlights, in the workflow view, the nodes that the cursor's line creates/changes/removes (strong) or reads (light). */
    updateLineHighlight() {
        if (!this.view || !this.lineInfo) {
            return;
        }
        let data = this.view.data;
        if (!data || !data.line_nodes || this.previewIsStale) {
            this.view.setLineHighlight(null);
            this.lineInfo.textContent = this.previewIsStale ? 'cursor line: (preview is out of date)' : '';
            return;
        }
        let affected = new Set();
        let referenced = new Set();
        for (let line of this.cursorLines()) {
            let entry = data.line_nodes[`${line}`];
            if (!entry) {
                continue;
            }
            for (let id of entry.affected) {
                affected.add(id);
            }
            for (let id of entry.referenced) {
                referenced.add(id);
            }
        }
        for (let id of affected) {
            referenced.delete(id);
        }
        this.view.setLineHighlight({ affected: affected, referenced: referenced });
        let parts = [];
        if (affected.size > 0) {
            parts.push(`${affected.size} changed`);
        }
        if (referenced.size > 0) {
            parts.push(`${referenced.size} read`);
        }
        this.lineInfo.textContent = parts.length > 0 ? `cursor line: ${parts.join(', ')}` : '';
    }

    /** Replaces the editor text. */
    setText(text) {
        this.caretKnown = false;
        this.textarea.value = text;
        this.textarea.scrollTop = 0;
        this.textarea.scrollLeft = 0;
    }

    /** True if the editor text differs from the script it was opened for. */
    differsFromTarget() {
        return this.target && this.target.text != this.textarea.value;
    }

    /** Closes the editor, asking first if there are changes that weren't applied. */
    close() {
        if (this.differsFromTarget() && !confirm('Close without applying your changes to the FlyPatch scripts?')) {
            return;
        }
        this.autocomplete.close();
        $(this.modal).modal('hide');
    }

    /**
     * Loads the workflow the view shows (patched or original) into Swarm's Comfy Workflow tab and switches to it.
     * The editor closes without touching the parameter, and keeps its text for the next time it opens.
     * @param retried True when re-sending after the server asked for the full input (see prepareUpload).
     */
    sendToComfy(retried = false) {
        let tab = document.getElementById('maintab_comfyworkflow');
        if (!tab) {
            this.showStatus('The Comfy Workflow tab isn\'t available here.', true);
            return;
        }
        let input;
        try {
            input = getGenInput();
        }
        catch (e) {
            this.showStatus(`Couldn't read the generate parameters: ${e}`, true);
            return;
        }
        let patched = this.view.mode == 'patched';
        let upload = this.prepareUpload(input, retried);
        this.showStatus(`Building the ${patched ? 'patched' : 'original'} workflow...`, false);
        genericRequest('FlyPatchFullWorkflow', { input: upload.input, new_fingerprints: upload.newFingerprints, script: this.textarea.value, patched: patched }, data => {
            if (data.need_full) {
                this.sentFingerprints.clear();
                if (!retried) {
                    this.sendToComfy(true);
                }
                return;
            }
            for (let fingerprint of Object.values(upload.newFingerprints)) {
                this.sentFingerprints.add(fingerprint);
            }
            this.kept = { targetText: this.target ? this.target.text : '', text: this.textarea.value, file: this.currentFile, fileText: this.fileText };
            this.autocomplete.close();
            this.diffDialog.close();
            $(this.modal).modal('hide');
            tab.click();
            this.loadIntoComfy(data.workflow, Date.now());
        }, 0, e => this.showStatus(`${e}`, true));
    }

    /** Waits for the Comfy Workflow tab's editor to be ready (it loads on first visit), then loads the API-format workflow into it. */
    loadIntoComfy(workflow, started) {
        let frame = document.getElementById('comfy_workflow_frame');
        let win = frame ? frame.contentWindow : null;
        if (!win || !win.app || !win.app.graph || !win.LiteGraph) {
            if (Date.now() - started > 60000) {
                showError('The Comfy Workflow tab didn\'t finish loading, so the workflow couldn\'t be put there.');
                return;
            }
            setTimeout(() => this.loadIntoComfy(workflow, started), 250);
            return;
        }
        // Like Swarm's own import: the clone works around litegraph's prototype handling.
        win.app.loadApiJson(win.LiteGraph.cloneObject(workflow));
    }

    /** Puts the editor text into the script it was opened for (now matching the saved script loaded or saved here, if any) and closes. */
    apply() {
        if (this.target) {
            this.target.apply(this.textarea.value, this.currentFile);
        }
        this.autocomplete.close();
        $(this.modal).modal('hide');
    }

    /** Called after every highlight update (any text change). */
    onTextChanged() {
        this.updateGutter();
        this.updateFileStatus();
        if (this.liveCheck && this.liveCheck.checked) {
            clearTimeout(this.previewTimer);
            this.previewTimer = setTimeout(() => this.runPreview(false), 900);
        }
    }

    /**
     * The node classes in the previewed workflow, with how many nodes of each: {class: count}, or null before the first preview.
     * Swarm's original workflow counts, plus nodes the patch created (which the script can also find).
     */
    workflowClasses() {
        let data = this.view ? this.view.data : null;
        if (!data || (!data.original && !data.patched)) {
            return null;
        }
        let counts = {};
        for (let workflow of [data.original, data.patched]) {
            let seen = {};
            for (let node of Object.values(workflow || {})) {
                seen[node.class_type] = (seen[node.class_type] || 0) + 1;
            }
            for (let name of Object.keys(seen)) {
                counts[name] = Math.max(counts[name] || 0, seen[name]);
            }
        }
        return counts;
    }

    /** Highlights the nodes the selector or name under the mouse stands for, using the spans from the latest preview of this exact text. */
    onEditorHover(e) {
        let data = this.view.data;
        let spans = data && data.spans && this.previewText == this.textarea.value ? data.spans : null;
        let pos = spans ? this.textPositionAt(e) : null;
        let best = null;
        if (pos) {
            for (let key of Object.keys(spans)) {
                let [line, col] = key.split(':').map(n => parseInt(n));
                let [endCol, ids] = spans[key];
                if (line == pos.line && pos.col >= col && pos.col < endCol && ids.length > 0 && (!best || endCol - col < best.width)) {
                    best = { width: endCol - col, ids: ids };
                }
            }
        }
        let key = best ? best.ids.join(',') : '';
        if (key != this.hoverKey) {
            this.hoverKey = key;
            this.view.setHoverHighlight(best ? new Set(best.ids) : null);
        }
    }

    /** The 1-based line and column of the character under the mouse in the editor, or null. Relies on the editor's monospace font. */
    textPositionAt(e) {
        let ta = this.textarea;
        let style = getComputedStyle(ta);
        let rect = ta.getBoundingClientRect();
        let x = e.clientX - rect.left - parseFloat(style.borderLeftWidth) - parseFloat(style.paddingLeft) + ta.scrollLeft;
        let y = e.clientY - rect.top - parseFloat(style.borderTopWidth) - parseFloat(style.paddingTop) + ta.scrollTop;
        let lineHeight = parseFloat(style.lineHeight);
        if (isNaN(lineHeight)) {
            lineHeight = parseFloat(style.fontSize) * 1.2;
        }
        if (x < 0 || y < 0) {
            return null;
        }
        let lines = ta.value.split('\n');
        let lineIndex = Math.floor(y / lineHeight);
        if (lineIndex >= lines.length) {
            return null;
        }
        if (!this.measureContext) {
            this.measureContext = document.createElement('canvas').getContext('2d');
        }
        this.measureContext.font = `${style.fontStyle} ${style.fontWeight} ${style.fontSize} ${style.fontFamily}`;
        let charWidth = this.measureContext.measureText('0123456789').width / 10;
        let tabSize = parseInt(style.tabSize) || 8;
        let text = lines[lineIndex];
        let visual = 0;
        for (let i = 0; i < text.length; i++) {
            let width = text[i] == '\t' ? tabSize - (visual % tabSize) : 1;
            if (x < (visual + width) * charWidth) {
                return { line: lineIndex + 1, col: i + 1 };
            }
            visual += width;
        }
        return null;
    }

    /** Editor-level shortcuts. */
    onEditorKey(e) {
        if (e.key == 's' && (e.ctrlKey || e.metaKey)) {
            e.preventDefault();
            this.save(false);
        }
        else if (e.key == 'Enter' && (e.ctrlKey || e.metaKey)) {
            e.preventDefault();
            this.runPreview();
        }
    }

    /** Redraws the line number gutter. */
    updateGutter() {
        if (!this.gutterInner) {
            return;
        }
        let count = this.textarea.value.split('\n').length;
        let html = '';
        for (let i = 1; i <= count; i++) {
            html += `<div class="${i == this.errorLine ? 'flypatch-gutter-error' : ''}">${i}</div>`;
        }
        this.gutterInner.innerHTML = html;
        this.gutterInner.style.transform = `translateY(${-this.textarea.scrollTop}px)`;
    }

    /** Selects the given line in the editor. */
    goToLine(line) {
        let lines = this.textarea.value.split('\n');
        let start = 0;
        for (let i = 0; i < line - 1 && i < lines.length; i++) {
            start += lines[i].length + 1;
        }
        let end = start + (lines[line - 1] || '').length;
        this.textarea.focus();
        this.textarea.setSelectionRange(start, end);
        let lineHeight = parseFloat(window.getComputedStyle(this.textarea).lineHeight) || 18;
        this.textarea.scrollTop = Math.max(0, (line - 4) * lineHeight);
    }

    /** True if node info has been loaded and isn't empty (it's empty while ComfyUI is still starting). */
    hasNodeInfo() {
        return this.nodeClasses != null && Object.keys(this.nodeClasses).length > 0;
    }

    /** Loads node info for autocomplete, output names and the node picker. Safe to call again; an empty result (backend still starting) is retried next time. */
    loadNodeInfo(then = null) {
        if (this.nodeInfoPending) {
            if (then) {
                this.nodeInfoCallbacks.push(then);
            }
            return;
        }
        this.nodeInfoPending = true;
        this.nodeInfoCallbacks = then ? [then] : [];
        let finish = () => {
            this.nodeInfoPending = false;
            for (let callback of this.nodeInfoCallbacks) {
                callback();
            }
            this.nodeInfoCallbacks = [];
        };
        genericRequest('FlyPatchNodeInfo', {}, data => {
            this.nodeClasses = data.classes;
            this.view.render();
            this.highlight.update();
            finish();
        }, 0, e => {
            console.log(`FlyPatch: couldn't load node info: ${e}`);
            finish();
        });
    }

    /** Reloads the saved-script dropdown, keeping (or setting) the current selection. */
    refreshFileList(then = null) {
        genericRequest('FlyPatchListScripts', {}, data => {
            let html = `<option value="">(New script)</option>`;
            for (let name of data.scripts) {
                html += `<option value="${escapeHtmlNoBr(name)}">${escapeHtmlNoBr(name)}</option>`;
            }
            this.fileSelect.innerHTML = html;
            if (!data.scripts.includes(this.currentFile)) {
                this.currentFile = '';
            }
            this.fileSelect.value = this.currentFile;
            this.updateFileStatus();
            if (then) {
                then();
            }
        });
    }

    /** Shows/hides the name box and the unsaved marker. */
    updateFileStatus() {
        if (!this.fileSelect) {
            return;
        }
        let isNew = this.currentFile == '';
        this.nameInput.style.display = isNew ? '' : 'none';
        this.modal.querySelector('.flypatch-delete-button').style.display = isNew ? 'none' : '';
        this.modal.querySelector('.flypatch-saveas-button').style.display = isNew ? 'none' : '';
        let dirty = this.textarea.value != this.fileText;
        this.fileStatus.textContent = isNew ? (this.textarea.value.length > 0 ? 'not saved' : '') : (dirty ? 'unsaved changes' : 'saved');
        this.fileStatus.classList.toggle('flypatch-dirty', dirty && this.textarea.value.length > 0);
    }

    /** Loads the script picked in the dropdown. */
    onFileSelected() {
        let name = this.fileSelect.value;
        if (this.textarea.value != this.fileText && this.textarea.value.length > 0 && !confirm('Discard unsaved changes in the editor?')) {
            this.fileSelect.value = this.currentFile;
            return;
        }
        if (name == '') {
            this.currentFile = '';
            this.fileText = '';
            this.nameInput.value = '';
            this.setText('');
            this.updateFileStatus();
            return;
        }
        genericRequest('FlyPatchLoadScript', { name: name }, data => {
            this.currentFile = data.name;
            this.fileText = data.script;
            this.setText(data.script);
            this.updateFileStatus();
            this.runPreview();
        });
    }

    /** Saves the script. New scripts (or 'Save As') use the name box. */
    save(asNew) {
        let isNew = asNew || this.currentFile == '';
        let name = this.currentFile;
        if (isNew) {
            if (asNew && this.currentFile != '') {
                name = prompt('Save as a new script named:', `${this.currentFile} copy`);
                if (!name) {
                    return;
                }
            }
            else {
                name = this.nameInput.value.trim();
                if (!name) {
                    this.nameInput.focus();
                    this.showStatus('Type a name for the new script first.', true);
                    return;
                }
            }
        }
        let text = this.textarea.value;
        let doSave = overwrite => {
            genericRequest('FlyPatchSaveScript', { name: name, script: text, overwrite: overwrite }, data => {
                this.currentFile = data.name;
                this.fileText = text;
                this.refreshFileList();
                this.showStatus(`Saved '${data.name}'.`, false);
                flyPatchHelper.onScriptSaved(data.name, text);
            }, 0, e => {
                if (!overwrite && `${e}`.includes('already exists') && confirm(`A script named '${name}' already exists. Overwrite it?`)) {
                    doSave(true);
                    return;
                }
                this.showStatus(`${e}`, true);
            });
        };
        doSave(!isNew);
    }

    /** Deletes the current saved script, after confirmation. */
    deleteFile() {
        if (!this.currentFile || !confirm(`Delete the saved script '${this.currentFile}' from disk? This can't be undone.`)) {
            return;
        }
        genericRequest('FlyPatchDeleteScript', { name: this.currentFile }, () => {
            this.showStatus(`Deleted '${this.currentFile}'.`, false);
            flyPatchHelper.onScriptSaved(this.currentFile, false);
            this.currentFile = '';
            this.fileText = '';
            this.refreshFileList();
        });
    }

    /** A quick fingerprint of a long string (length plus a hash of evenly spaced samples and the tail), used to recognize unchanged big inputs. */
    fingerprint(text) {
        let hash = 2166136261;
        let step = Math.max(1, Math.floor(text.length / 8192));
        for (let i = 0; i < text.length; i += step) {
            hash = Math.imul(hash ^ text.charCodeAt(i), 16777619);
        }
        for (let i = Math.max(0, text.length - 512); i < text.length; i++) {
            hash = Math.imul(hash ^ text.charCodeAt(i), 16777619);
        }
        return `${text.length.toString(36)}-${(hash >>> 0).toString(36)}`;
    }

    /**
     * Prepares the generate input for a preview request: big values (images, videos) the server already has from an earlier preview
     * are replaced by a short reference, so they aren't uploaded and parsed again on every keystroke.
     * Returns {input, newFingerprints}, where newFingerprints maps input paths ("key" or "key.index") of big values sent in full to their fingerprints.
     */
    prepareUpload(input, sendEverything) {
        let minLength = 32768;
        let result = {};
        let newFingerprints = {};
        let handle = (path, value) => {
            if (typeof value != 'string' || value.length < minLength) {
                return value;
            }
            let fingerprint = this.fingerprint(value);
            if (!sendEverything && this.sentFingerprints.has(fingerprint)) {
                return `flypatch-cached:${fingerprint}`;
            }
            newFingerprints[path] = fingerprint;
            return value;
        };
        for (let key of Object.keys(input)) {
            let value = input[key];
            if (Array.isArray(value)) {
                result[key] = value.map((v, i) => handle(`${key}.${i}`, v));
            }
            else {
                result[key] = handle(key, value);
            }
        }
        return { input: result, newFingerprints: newFingerprints };
    }

    /** Shows a short status message in the top bar. */
    showStatus(text, isError) {
        this.fileStatus.textContent = text;
        this.fileStatus.classList.toggle('flypatch-dirty', isError);
        clearTimeout(this.statusTimer);
        this.statusTimer = setTimeout(() => this.updateFileStatus(), 4000);
    }

    /** Updates the node count / diff summary. */
    updateStats() {
        let stats = this.view.stats();
        if (!stats) {
            this.statsElem.textContent = '';
            return;
        }
        let text = `${stats.nodes} nodes`;
        if (this.view.mode == 'patched') {
            text += ` · ${stats.created} new · ${stats.changed} changed · ${stats.rewired} rewired · ${stats.removed} removed`;
        }
        this.statsElem.textContent = text;
    }

    /**
     * Asks the server for the original and patched workflows for the current generate-tab parameters.
     * @param manual True for explicit refreshes (button, Ctrl+Enter, opening, loading). Automatic (live) refreshes keep showing the last working preview while the script has an error, since it's usually just half-typed.
     * @param retried True when re-sending after the server asked for the full input (see prepareUpload).
     */
    runPreview(manual = true, retried = false) {
        clearTimeout(this.previewTimer);
        let input;
        try {
            input = getGenInput();
        }
        catch (e) {
            this.renderMessages({ patch_error: `Couldn't read the generate parameters: ${e}` });
            return;
        }
        let seq = ++this.previewSeq;
        this.statsElem.textContent = 'generating preview...';
        let upload = this.prepareUpload(input, retried);
        let script = this.textarea.value;
        genericRequest('FlyPatchPreview', { input: upload.input, new_fingerprints: upload.newFingerprints, script: script }, data => {
            if (seq != this.previewSeq) {
                return;
            }
            if (data.need_full) {
                // The server dropped a big value we referred to: send everything once more.
                this.sentFingerprints.clear();
                if (!retried) {
                    this.runPreview(manual, true);
                }
                return;
            }
            for (let fingerprint of Object.values(upload.newFingerprints)) {
                this.sentFingerprints.add(fingerprint);
            }
            let keepOld = !manual && data.patch_error && this.lastGoodPreview;
            if (keepOld) {
                this.previewIsStale = true;
            }
            else {
                this.previewIsStale = !!data.patch_error;
                this.previewText = script;
                this.view.setData(data);
                if (!data.patch_error) {
                    this.lastGoodPreview = data;
                }
            }
            this.renderMessages(data, keepOld);
            this.updateStats();
            this.updateLineHighlight();
        }, 0, e => {
            if (seq != this.previewSeq) {
                return;
            }
            let keepOld = !manual && this.lastGoodPreview;
            if (!keepOld) {
                this.previewText = null;
                this.view.setData(null);
            }
            this.previewIsStale = true;
            this.renderMessages({ patch_error: `${e}` }, keepOld);
            this.updateStats();
            this.updateLineHighlight();
        });
    }

    /**
     * Shows the patch error, warnings, logs and dumps below the editor.
     * @param data The preview response.
     * @param keptOld True if the workflow view still shows the last working preview instead of this one.
     */
    renderMessages(data, keptOld = false) {
        let html = '';
        this.errorLine = data.error_line || 0;
        if (data.patch_error) {
            let note = keptOld ? '\n<i>The workflow view still shows the last working version (press Refresh to see this one).</i>' : (data.partial ? '\n<i>The Patched view shows the workflow as it was when the error happened.</i>' : '');
            html += `<div class="flypatch-msg flypatch-msg-error" data-line="${this.errorLine}">${escapeHtmlNoBr(data.patch_error)}${note}</div>`;
        }
        if (data.original_error) {
            html += `<div class="flypatch-msg flypatch-msg-error">Swarm couldn't build the workflow for the current parameters: ${escapeHtmlNoBr(data.original_error)}</div>`;
        }
        for (let msg of data.messages || []) {
            let line = msg.line ? `<span class="flypatch-msg-line">line ${msg.line}</span>` : '';
            if (msg.kind == 'dump') {
                html += `<details class="flypatch-msg flypatch-msg-dump" data-line="${msg.line}"><summary>${line} log (nodes)</summary><pre>${escapeHtmlNoBr(msg.text)}</pre></details>`;
            }
            else {
                html += `<div class="flypatch-msg flypatch-msg-${msg.kind}" data-line="${msg.line}">${line} ${escapeHtmlNoBr(msg.text)}</div>`;
            }
        }
        if (html == '' && data.patched) {
            html = `<div class="flypatch-msg flypatch-msg-ok">Patch OK.</div>`;
        }
        this.messages.innerHTML = html;
        this.updateGutter();
    }
}

flyPatchEditor = new FlyPatchEditor();

/**
 * The FlyPatch group on the generate tab: a list of scripts to apply, in order. Each entry picks a saved script and shows a short summary, its
 * settings ('param' controls) and an Edit button. The entries are joined into the FlyPatch Script parameter, each after a marker line
 * ('# --- FlyPatch: name ---'), which is how the list is read back from presets and image metadata. A name that isn't saved on this server just
 * stays a script of its own. The names also go into the FlyPatch Scripts parameter, which is only informational.
 */
class FlyPatchHelper {
    constructor() {
        /** The list: [{name, text}]. name is the saved script it came from, or '' for a script of its own (or an empty entry). */
        this.entries = [];
        /** Saved script names, or null until listed. */
        this.savedNames = null;
        /** Saved scripts' texts by name (null while loading, false if missing). */
        this.savedTexts = {};
        /** The parameter text the list last wrote (to tell its own changes from presets and reused parameters). */
        this.written = null;
        postParamBuildSteps.push(() => this.attach());
    }

    /** The marker line before each script in the joined parameter text. */
    static markerFor(name) {
        return `# --- FlyPatch: ${name || '(custom)'} ---`;
    }

    /** Splits the parameter text back into entries. Text before any marker (eg written by hand) becomes a script of its own. */
    static split(text) {
        let parts = [];
        let current = null;
        for (let line of text.split('\n')) {
            let match = line.match(/^# --- FlyPatch: (.*) ---$/);
            if (match) {
                current = { name: match[1] == '(custom)' ? '' : match[1], lines: [] };
                parts.push(current);
                continue;
            }
            if (!current) {
                current = { name: '', lines: [] };
                parts.push(current);
            }
            current.lines.push(line);
        }
        return parts.map(p => ({ name: p.name, text: p.lines.join('\n').replace(/^\n+/, '').replace(/\s+$/, '') })).filter(p => p.text.length > 0);
    }

    /** Joins entries into the parameter text (empty entries are left out). */
    static join(entries) {
        return entries.filter(e => e.text.trim().length > 0).map(e => `${FlyPatchHelper.markerFor(e.name)}\n${e.text.replace(/\s+$/, '')}\n`).join('\n');
    }

    /** Hides Swarm's own fields for the two parameters (they keep the values) and shows the list instead. */
    attach() {
        let scriptInput = document.getElementById('input_flypatchscript');
        if (!scriptInput || scriptInput.dataset.flypatchAttached) {
            return;
        }
        scriptInput.dataset.flypatchAttached = 'true';
        this.scriptInput = scriptInput;
        this.namesInput = document.getElementById('input_flypatchscripts');
        let scriptBox = scriptInput.closest('.auto-input') || scriptInput;
        this.root = createDiv(null, 'flypatch-list');
        scriptBox.before(this.root);
        // A class rather than an inline style: Swarm sets parameter boxes' display itself (eg for feature checks), which would show them again.
        scriptBox.classList.add('flypatch-hidden-param');
        let namesBox = this.namesInput ? (this.namesInput.closest('.auto-input') || this.namesInput) : null;
        if (namesBox) {
            namesBox.classList.add('flypatch-hidden-param');
        }
        for (let eventName of ['input', 'change']) {
            scriptInput.addEventListener(eventName, () => {
                if (scriptInput.value != this.written) {
                    this.readParam();
                }
            });
        }
        this.readParam();
        this.refreshSaved();
    }

    /** Rebuilds the list from the parameter (eg after loading a preset or reusing an image's parameters). */
    readParam() {
        this.written = this.scriptInput.value;
        this.entries = FlyPatchHelper.split(this.scriptInput.value);
        for (let entry of this.entries) {
            if (entry.name) {
                this.loadSaved(entry.name);
            }
        }
        this.render();
    }

    /** Lists the saved scripts again, then redraws. */
    refreshSaved() {
        genericRequest('FlyPatchListScripts', {}, data => {
            this.savedNames = data.scripts;
            this.render();
        });
    }

    /** Loads a saved script's text (once), then calls back with it (or null if there's no such script). */
    loadSaved(name, then = null) {
        let known = this.savedTexts[name];
        if (typeof known == 'string' || known === false) {
            // Strict: false means missing, unlike an empty script.
            if (then) {
                then(known === false ? null : known);
            }
            return;
        }
        genericRequest('FlyPatchLoadScript', { name: name }, data => {
            this.savedTexts[name] = data.script;
            this.render();
            if (then) {
                then(data.script);
            }
        }, 0, () => {
            this.savedTexts[name] = false;
            this.render();
            if (then) {
                then(null);
            }
        });
    }

    /** Called by the editor after it saved a script (or deleted one: text false): remember that, and refresh the names. */
    onScriptSaved(name, text) {
        this.savedTexts[name] = text;
        this.refreshSaved();
    }

    /** Writes the list into the parameters, and turns the FlyPatch group on when there's a script. */
    write() {
        let text = FlyPatchHelper.join(this.entries);
        this.written = text;
        this.scriptInput.value = text;
        triggerChangeFor(this.scriptInput);
        if (this.namesInput) {
            this.namesInput.value = this.entries.filter(e => e.name && e.text.trim().length > 0).map(e => e.name).join(', ');
            triggerChangeFor(this.namesInput);
        }
        let groupToggle = document.getElementById('input_group_content_flypatch_toggle');
        if (groupToggle && !groupToggle.checked && text.length > 0) {
            groupToggle.checked = true;
            triggerChangeFor(groupToggle);
        }
    }

    /** Names a script sets (assignments, params, loop variables), to warn when two scripts in the list share one. */
    static namesSet(text) {
        let names = new Set();
        let regex = /^[ \t]*(?:param[ \t]+|for[ \t]+)?([A-Za-z_]\w*)[ \t]*(?:=(?!=)|[ \t]in[ \t])/gm;
        let match;
        while ((match = regex.exec(text)) != null) {
            if (!flyPatchSyntax.statementKeywords.includes(match[1]) || match[0].trimStart().startsWith('param')) {
                names.add(match[1]);
            }
        }
        return names;
    }

    /** A short summary of a script: its description (a comment at the top), size, hooks and settings. */
    summary(entry) {
        let lines = entry.text.split('\n');
        let description = '';
        for (let line of lines) {
            let trimmed = line.trim();
            if (trimmed.length == 0) {
                continue;
            }
            if (trimmed.startsWith('#')) {
                description = trimmed.replace(/^#+\s*/, '');
            }
            break;
        }
        let code = lines.filter(l => l.trim().length > 0 && !l.trim().startsWith('#'));
        let hooks = [...new Set(lines.map(l => l.match(/^on[ \t]+(\w+)[ \t]*:/)).filter(m => m).map(m => m[1]))];
        let params = FlyPatchParamControls.paramsOf(entry.text).length;
        let stats = [`${code.length} line${code.length == 1 ? '' : 's'}`];
        if (hooks.length > 0) {
            stats.push(`on ${hooks.join(', ')}`);
        }
        if (params > 0) {
            stats.push(`${params} setting${params == 1 ? '' : 's'}`);
        }
        return { description: description, stats: stats.join(' · ') };
    }

    /** Notes about an entry: not saved on this server, changed from the saved script (settings aside), or sharing names with another entry. */
    notes(entry, index) {
        let notes = [];
        if (entry.name) {
            let saved = this.savedTexts[entry.name];
            if (saved === false || (this.savedNames && !this.savedNames.includes(entry.name))) {
                notes.push({ text: 'not saved on this server (kept as its own script)', kind: 'warn' });
            }
            else if (typeof saved == 'string' && FlyPatchParamControls.withoutParamValues(saved).trim() != FlyPatchParamControls.withoutParamValues(entry.text).trim()) {
                notes.push({ text: 'edited (differs from the saved script)', kind: 'info' });
            }
        }
        let mine = FlyPatchHelper.namesSet(entry.text);
        let shared = new Set();
        this.entries.forEach((other, i) => {
            if (i != index) {
                for (let name of FlyPatchHelper.namesSet(other.text)) {
                    if (mine.has(name)) {
                        shared.add(name);
                    }
                }
            }
        });
        if (shared.size > 0) {
            notes.push({ text: `shares names with another script: ${[...shared].join(', ')} (the later one wins)`, kind: 'warn' });
        }
        return notes;
    }

    /** Draws the list: one compact row per script, then the 'Add script' dropdown. */
    render() {
        if (!this.root) {
            return;
        }
        this.entries = this.entries.filter(e => e.text.trim().length > 0);
        this.root.innerHTML = '';
        this.entries.forEach((entry, index) => this.root.appendChild(this.entryElement(entry, index)));
        this.root.appendChild(this.addElement());
    }

    /** Opens the editor for a script in the list (or, for a new one, adds it when applied with some text). */
    edit(entry) {
        let saved = this.savedTexts[entry.name];
        flyPatchEditor.open({
            text: entry.text,
            name: entry.name,
            savedText: typeof saved == 'string' ? saved : null,
            apply: (text, name) => {
                entry.text = text;
                entry.name = name || '';
                if (!this.entries.includes(entry) && text.trim().length > 0) {
                    this.entries.push(entry);
                }
                this.write();
                this.render();
            }
        });
    }

    /** The 'Add script' dropdown: picking a saved script adds it to the end of the list; 'New script' opens the editor on a blank one. */
    addElement() {
        let select = document.createElement('select');
        select.className = 'flypatch-add-select';
        select.title = 'Add a script to the list (scripts run in list order)';
        // '*' can't be in a saved script's name, so it marks the 'New script' choice.
        let options = `<option value="">+ Add script...</option><option value="*new">New script...</option>`;
        let names = this.savedNames || [];
        if (names.length > 0) {
            options += `<optgroup label="Saved scripts">${names.map(n => `<option value="${escapeHtmlNoBr(n)}">${escapeHtmlNoBr(n)}</option>`).join('')}</optgroup>`;
        }
        select.innerHTML = options;
        select.addEventListener('change', () => {
            let name = select.value;
            select.value = '';
            if (!name) {
                return;
            }
            if (name == '*new') {
                this.edit({ name: '', text: '' });
                return;
            }
            delete this.savedTexts[name];
            this.loadSaved(name, text => {
                if (text == null || text.trim().length == 0) {
                    return;
                }
                this.entries.push({ name: name, text: text });
                this.write();
                this.render();
            });
        });
        return select;
    }

    /** The element for one script: its name (click to edit) with move/edit/remove buttons, then its summary, notes and settings. */
    entryElement(entry, index) {
        let element = createDiv(null, 'flypatch-entry');
        let nameHtml;
        if (entry.name) {
            let slash = entry.name.lastIndexOf('/');
            let folder = slash >= 0 ? `<span class="flypatch-entry-folder">${escapeHtmlNoBr(entry.name.substring(0, slash + 1))}</span>` : '';
            nameHtml = `${folder}${escapeHtmlNoBr(entry.name.substring(slash + 1))}`;
        }
        else {
            nameHtml = `<span class="flypatch-entry-own">own script</span>`;
        }
        let button = (cls, label, title, disabled = false) => `<button class="basic-button flypatch-icon-button ${cls}" title="${title}"${disabled ? ' disabled' : ''}>${label}</button>`;
        let tools = '';
        if (this.entries.length > 1) {
            tools += button('flypatch-entry-up', '&uarr;', 'Run earlier', index == 0) + button('flypatch-entry-down', '&darr;', 'Run later', index == this.entries.length - 1);
        }
        tools += button('flypatch-entry-edit', '&#9998;', 'Edit in the FlyPatch editor') + button('flypatch-entry-remove', '&times;', 'Remove from the list');
        let summary = this.summary(entry);
        let html = `<div class="flypatch-entry-head"><span class="flypatch-entry-name" title="${escapeHtmlNoBr(entry.name || 'A script of its own (not a saved one)')}: click to edit">${nameHtml}</span><span class="flypatch-entry-tools">${tools}</span></div>`;
        html += `<div class="flypatch-entry-info">${summary.description ? `<span class="flypatch-entry-desc">${escapeHtmlNoBr(summary.description)}</span>` : ''}<span class="flypatch-entry-stats">${escapeHtmlNoBr(summary.stats)}</span></div>`;
        for (let note of this.notes(entry, index)) {
            html += `<div class="flypatch-entry-note fp-note-${note.kind}">${escapeHtmlNoBr(note.text)}</div>`;
        }
        html += `<div class="flypatch-param-controls"></div>`;
        element.innerHTML = html;
        let on = (selector, action) => {
            let elem = element.querySelector(selector);
            if (elem) {
                elem.addEventListener('click', action);
            }
        };
        let move = offset => {
            let target = index + offset;
            if (target < 0 || target >= this.entries.length) {
                return;
            }
            [this.entries[index], this.entries[target]] = [this.entries[target], this.entries[index]];
            this.write();
            this.render();
        };
        on('.flypatch-entry-name', () => this.edit(entry));
        on('.flypatch-entry-edit', () => this.edit(entry));
        on('.flypatch-entry-up', () => move(-1));
        on('.flypatch-entry-down', () => move(1));
        on('.flypatch-entry-remove', () => {
            this.entries.splice(index, 1);
            this.write();
            this.render();
        });
        new FlyPatchParamControls(element.querySelector('.flypatch-param-controls'), `flypatch_entry${index}`, () => entry.text, text => {
            entry.text = text;
            this.write();
        });
        return element;
    }
}

flyPatchHelper = new FlyPatchHelper();
